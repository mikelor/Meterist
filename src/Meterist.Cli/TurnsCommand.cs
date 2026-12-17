using System.CommandLine;
using System.Globalization;
using Meterist.Core.Extraction;
using Meterist.Core.Persistence;
using Meterist.Core.Vendors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spectre.Console;

/// <summary>
/// The <c>turns</c> command group: capture and label a vendor's assistant turns for the model-selection evaluation (epic #120).
/// Evaluation tooling for test tenants, not billing, and not part of the daily run. Nothing here prints a prompt or a user: the
/// output is counts and warnings.
/// </summary>
internal static class TurnsCommand
{
    private const string DefaultVendor = "gemini-enterprise";

    public static Command Build(IHost host)
    {
        var tenantOption = new Option<string>("--tenant") { Description = "Tenant identifier", Required = true };
        var vendorOption = new Option<string>("--vendor")
        {
            Description = "Vendor short name (only gemini-enterprise has turn capture so far)",
            DefaultValueFactory = _ => DefaultVendor,
        };
        var sinceOption = new Option<string?>("--since")
        {
            Description = "Start of the window, in UTC: an ISO date or date-time (2026-12-01 or 2026-12-01T10:00:00Z) or how long ago "
                + "(30m, 24h, 7d, 2w; lowercase). Default: 24 hours before --until. The vendor keeps its logs 30 days, so a pull cannot "
                + "start earlier than that or span more.",
        };
        var untilOption = new Option<string?>("--until")
        {
            Description = "End of the window, in UTC, in the same forms. Default now.",
        };
        var labelSinceOption = new Option<string?>("--since")
        {
            Description = "Required. Start of the turns to label, in UTC: an ISO date or date-time or how long ago (24h, 7d). Any age: the "
                + "turns are already stored.",
        };
        var labelUntilOption = new Option<string?>("--until")
        {
            Description = "Required. End of the turns to label, in UTC, in the same forms.",
        };
        var labelOption = new Option<string?>("--run-label")
        {
            Description = "A free-text label (at most 128 characters) put on every turn this pull reads, for example the name of an evaluation session.",
        };
        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Read the window and show what would be stored, without writing anything",
        };

        static (VendorIdentity? Vendor, int Exit) ResolveVendor(string? shortName)
        {
            var vendor = VendorCatalog.FindByShortName(shortName ?? DefaultVendor);
            if (vendor is null)
            {
                AnsiConsole.MarkupLine($"[red]Unknown vendor short name '{Markup.Escape(shortName ?? string.Empty)}'.[/] Known vendors: "
                    + string.Join(", ", VendorCatalog.All.Select(v => v.ShortName)));
                return (null, 1);
            }

            return (vendor, 0);
        }

        // ---- turns pull
        var pullCommand = new Command(
            "pull",
            "Read a vendor's assistant turns for a window (who asked, in which mode, which model ran, the calls and tokens behind it) "
            + "and store them. Safe to repeat: turns are keyed by the vendor's trace id and a stored turn is never made worse by a later "
            + "read. Run at least monthly while you need the history, because the vendor keeps its logs 30 days. Read-only against the "
            + "vendor; prompt text is stored only if the tenant's credential has PromptCapture on (test tenants only).");
        pullCommand.Options.Add(tenantOption);
        pullCommand.Options.Add(vendorOption);
        pullCommand.Options.Add(sinceOption);
        pullCommand.Options.Add(untilOption);
        pullCommand.Options.Add(labelOption);
        pullCommand.Options.Add(dryRunOption);

        pullCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var tenantId = parseResult.GetValue(tenantOption)!;
            var dryRun = parseResult.GetValue(dryRunOption);
            var (vendor, exit) = ResolveVendor(parseResult.GetValue(vendorOption));
            if (vendor is null)
            {
                return exit;
            }

            using var scope = host.Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<TurnPullService>();

            try
            {
                var (since, until) = service.ResolveWindow(parseResult.GetValue(sinceOption), parseResult.GetValue(untilOption));
                var outcome = await service.PullAsync(
                    tenantId, vendor.Id, since, until, parseResult.GetValue(labelOption), dryRun, cancellationToken);
                Write(outcome, tenantId, vendor, dryRun);
                return 0;
            }
            catch (InvalidOperationException ex)
            {
                // The messages of these are written not to carry a user, a prompt or an id.
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Something unvetted (for example from the database): only its type is shown, because what it carries is not known to
                // be free of turn data.
                AnsiConsole.MarkupLine($"[red]The pull failed ({Markup.Escape(ex.GetType().Name)}); nothing more is shown because turn data is sensitive.[/]");
                return 1;
            }
        });

        // ---- turns label
        var userOption = new Option<string?>("--user")
        {
            Description = "Only label this user's turns (the user id as stored, a lowercased email)",
        };
        var labelValueOption = new Option<string>("--label") { Description = "The label to set (at most 128 characters)", Required = true };
        var labelCommand = new Command(
            "label",
            "Set the run label on turns already stored, by the time the vendor logged them (UTC). Both --since and --until are needed. "
            + "Use it to mark an evaluation session after the fact.");
        labelCommand.Options.Add(tenantOption);
        labelCommand.Options.Add(vendorOption);
        labelCommand.Options.Add(labelSinceOption);
        labelCommand.Options.Add(labelUntilOption);
        labelCommand.Options.Add(userOption);
        labelCommand.Options.Add(labelValueOption);

        labelCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var tenantId = parseResult.GetValue(tenantOption)!;
            var (vendor, exit) = ResolveVendor(parseResult.GetValue(vendorOption));
            if (vendor is null)
            {
                return exit;
            }

            using var scope = host.Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<ITurnRepository>();

            try
            {
                var (since, until) = TurnPullWindow.ResolveForStored(
                    parseResult.GetValue(labelSinceOption), parseResult.GetValue(labelUntilOption), DateTime.UtcNow);
                var user = parseResult.GetValue(userOption);
                var count = await repository.SetRunLabelAsync(
                    tenantId, vendor.Id, since, until, user?.Trim().ToLowerInvariant(), parseResult.GetValue(labelValueOption)!.Trim(), cancellationToken);

                AnsiConsole.MarkupLine(
                    $"[bold]Meterist[/] — labelled {count.ToString(CultureInfo.InvariantCulture)} turn(s) for [yellow]{Markup.Escape(tenantId)}[/] / "
                    + $"{Markup.Escape(vendor.DisplayName)}, {Utc(since)} to {Utc(until)} UTC.");
                return 0;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }
        });

        var turnsCommand = new Command("turns", "Assistant turns for the model-selection evaluation: which model answered which prompt (test tenants)");
        turnsCommand.Subcommands.Add(pullCommand);
        turnsCommand.Subcommands.Add(labelCommand);
        return turnsCommand;
    }

    // Counts and warnings only: no turn, user, prompt or id is ever written.
    private static void Write(TurnPullOutcome outcome, string tenantId, VendorIdentity vendor, bool dryRun)
    {
        var fetch = outcome.Fetch;
        var count = outcome.TurnCount;
        var traced = count - fetch.UntracedTurns;
        var stored = outcome.Stored;

        AnsiConsole.MarkupLine(
            $"[bold]Meterist[/] — turns for [yellow]{Markup.Escape(tenantId)}[/] / {Markup.Escape(vendor.DisplayName)}, "
            + $"{Utc(outcome.Since)} to {Utc(outcome.Until)} UTC" + (dryRun ? " [grey](dry run: nothing written)[/]" : string.Empty));
        AnsiConsole.MarkupLine($"  Read {count} turn(s): {traced} with a trace, {fetch.UntracedTurns} without.");

        var notes = new List<string>();
        if (fetch.UnmatchedTraces > 0) notes.Add($"{fetch.UnmatchedTraces} trace(s) with no turn in the window were ignored");
        if (fetch.DuplicateEntries > 0) notes.Add($"{fetch.DuplicateEntries} repeated log entr{(fetch.DuplicateEntries == 1 ? "y was" : "ies were")} combined");
        if (fetch.SkippedEntries > 0) notes.Add($"{fetch.SkippedEntries} entr{(fetch.SkippedEntries == 1 ? "y" : "ies")} could not be used");
        if (fetch.TurnsWithoutUser > 0) notes.Add($"{fetch.TurnsWithoutUser} turn(s) had no user");
        if (fetch.ElidedPrompts > 0) notes.Add($"{fetch.ElidedPrompts} prompt(s) were replaced by a placeholder");
        if (notes.Count > 0)
        {
            AnsiConsole.MarkupLine($"  {Markup.Escape(string.Join("; ", notes))}.");
        }

        var parts = new List<string>();
        if (stored.Inserted > 0) parts.Add($"{stored.Inserted} new");
        if (stored.Updated > 0) parts.Add($"{stored.Updated} updated");
        if (stored.Unchanged > 0) parts.Add($"{stored.Unchanged} unchanged");
        AnsiConsole.MarkupLine($"  {(dryRun ? "Would store" : "Stored")}: {(parts.Count == 0 ? "nothing" : string.Join(", ", parts))}.");

        foreach (var warning in outcome.Warnings)
        {
            AnsiConsole.MarkupLine($"  [yellow]Warning:[/] {Markup.Escape(warning)}");
        }
    }

    private static string Utc(DateTime value) => value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

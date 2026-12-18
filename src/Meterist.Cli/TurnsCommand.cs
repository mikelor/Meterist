using System.CommandLine;
using System.Globalization;
using Meterist.Core.Extraction;
using Meterist.Core.Models;
using Meterist.Core.Persistence;
using Meterist.Core.Reporting;
using Meterist.Core.Secrets;
using Meterist.Core.Vendors;
using Meterist.Vendors.GeminiEnterprise;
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
    /// <summary>A report with more turns than this prints a hint to use a narrower window; the file is large and slow to open.</summary>
    private const int LargeReportTurns = 3000;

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

        // ---- shared filters for reading stored turns (list, export)
        var readSinceOption = new Option<string?>("--since")
        {
            Description = "Start of the turns to show, by the time the vendor logged them, in UTC: an ISO date or date-time or how long ago "
                + "(24h, 7d). Default: 24 hours before --until. Any age: the turns are already stored.",
        };
        var readUntilOption = new Option<string?>("--until") { Description = "End of the turns to show, in UTC, in the same forms. Default now." };
        var readUserOption = new Option<string?>("--user") { Description = "Only this user's turns (the user id as stored, a lowercased email)" };
        var readLabelOption = new Option<string?>("--run-label") { Description = "Only turns with this run label" };

        static TurnQuery BuildQuery(string tenantId, VendorIdentity vendor, ParseResult parseResult,
            Option<string?> since, Option<string?> until, Option<string?> user, Option<string?> label)
        {
            var (start, end) = TurnPullWindow.ResolveForQuery(parseResult.GetValue(since), parseResult.GetValue(until), DateTime.UtcNow);
            return new TurnQuery(tenantId, vendor.Id, start, end, parseResult.GetValue(user)?.Trim().ToLowerInvariant(), parseResult.GetValue(label)?.Trim());
        }

        // ---- turns list
        var limitOption = new Option<int>("--limit")
        {
            Description = "Show at most this many turns (the newest). Default 200.",
            DefaultValueFactory = _ => 200,
        };
        var listCommand = new Command(
            "list",
            "Show stored turns in a table: when (the audit log's time, when the turn finished), who, the mode, the audit-log model, the models in the recorded calls, calls, tokens and "
            + "time. Never shows a prompt: use turns export for those.");
        listCommand.Options.Add(tenantOption);
        listCommand.Options.Add(vendorOption);
        listCommand.Options.Add(readSinceOption);
        listCommand.Options.Add(readUntilOption);
        listCommand.Options.Add(readUserOption);
        listCommand.Options.Add(readLabelOption);
        listCommand.Options.Add(limitOption);

        listCommand.SetAction(async (parseResult, cancellationToken) =>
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
                var query = BuildQuery(tenantId, vendor, parseResult, readSinceOption, readUntilOption, readUserOption, readLabelOption);
                var limit = parseResult.GetValue(limitOption);
                if (limit < 1)
                {
                    AnsiConsole.MarkupLine("[red]--limit must be 1 or more.[/]");
                    return 1;
                }

                var turns = await repository.QueryAsync(query, cancellationToken);
                WriteList(turns, tenantId, vendor, query, limit);
                return 0;
            }
            catch (InvalidOperationException ex)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AnsiConsole.MarkupLine($"[red]The list failed ({Markup.Escape(ex.GetType().Name)}); nothing more is shown because turn data is sensitive.[/]");
                return 1;
            }
        });

        // ---- turns export
        var outOption = new Option<string?>("--out")
        {
            Description = "CSV file to write. Default: artifacts/evaluation/turns-<tenant>-<date and time>.csv (artifacts/ is not committed to git; evaluation files get their own folder so they are not sent with client reports).",
        };
        var noPromptsOption = new Option<bool>("--no-prompts")
        {
            Description = "Leave the prompt column empty even where prompt text is stored",
        };
        var noLinksOption = new Option<bool>("--no-links")
        {
            Description = "Leave out the links to the raw trace and log entry in the vendor's console",
        };
        var forceOption = new Option<bool>("--force") { Description = "Overwrite the file if it already exists" };
        var exportCommand = new Command(
            "export",
            "Write stored turns to a CSV file for evaluators: time, user, mode, models, tokens, duration, the model chain and steps, the prompt "
            + "text where it was stored, and links to the raw trace and log entry. The file holds user identities and prompts: keep it out of "
            + "anything you commit or share.");
        exportCommand.Options.Add(tenantOption);
        exportCommand.Options.Add(vendorOption);
        exportCommand.Options.Add(readSinceOption);
        exportCommand.Options.Add(readUntilOption);
        exportCommand.Options.Add(readUserOption);
        exportCommand.Options.Add(readLabelOption);
        exportCommand.Options.Add(outOption);
        exportCommand.Options.Add(noPromptsOption);
        exportCommand.Options.Add(noLinksOption);
        exportCommand.Options.Add(forceOption);

        exportCommand.SetAction(async (parseResult, cancellationToken) =>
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
                var query = BuildQuery(tenantId, vendor, parseResult, readSinceOption, readUntilOption, readUserOption, readLabelOption);
                var path = parseResult.GetValue(outOption);
                if (string.IsNullOrWhiteSpace(path))
                {
                    path = Path.Combine("artifacts", "evaluation", $"turns-{SafeFileName(tenantId)}-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
                }

                var force = parseResult.GetValue(forceOption);
                if (File.Exists(path) && !force)
                {
                    AnsiConsole.MarkupLine($"[red]{Markup.Escape(Path.GetFullPath(path))} already exists.[/] Use --force to overwrite it or --out for another file.");
                    return 1;
                }

                var turns = await repository.QueryAsync(query, cancellationToken);

                // Links need the project, which is in the tenant's credential and not on the turn.
                var (project, linksNote) = await ResolveLinkProjectAsync(scope.ServiceProvider, tenantId, vendor, parseResult.GetValue(noLinksOption), cancellationToken);

                var options = new TurnCsvOptions
                {
                    IncludePrompts = !parseResult.GetValue(noPromptsOption),
                    TraceLink = project is null ? null : t => GeminiConsoleLinks.TraceUrl(project, t.TraceId),
                    LogLink = project is null ? null : t => GeminiConsoleLinks.LogEntryUrl(project, t.LogInsertId, t.OccurredAt),
                };

                // Written to a temporary file and moved into place, so a failure never leaves a partial file that may hold prompts.
                var (fullPath, written) = TurnExportFile.Write(path, force, turns, options);

                var withPrompts = options.IncludePrompts ? turns.Count(t => !string.IsNullOrEmpty(t.PromptText)) : 0;
                AnsiConsole.MarkupLine(
                    $"[bold]Meterist[/] — wrote {written} turn(s) for [yellow]{Markup.Escape(tenantId)}[/] / {Markup.Escape(vendor.DisplayName)}, "
                    + $"{Utc(query.Since!.Value)} to {Utc(query.Until!.Value)} UTC, to {Markup.Escape(fullPath)}.");
                AnsiConsole.MarkupLine(
                    $"  [yellow]The file holds user identities{(withPrompts > 0 ? $" and the prompt text of {withPrompts} turn(s)" : string.Empty)}: keep it out of "
                    + $"anything you commit or share.[/]{Markup.Escape(linksNote)}");
                return 0;
            }
            catch (InvalidOperationException ex)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Something unvetted (the database, the file system, a bad --out): only its type is shown, because what it carries is
                // not known to be free of turn data.
                AnsiConsole.MarkupLine($"[red]The export failed ({Markup.Escape(ex.GetType().Name)}); nothing more is shown because turn data is sensitive. Check the path and its permissions.[/]");
                return 1;
            }
        });

        // ---- turns report
        var reportOutOption = new Option<string?>("--out")
        {
            Description = "HTML file to write. Default: artifacts/evaluation/turns-<tenant>-<date and time>.html (artifacts/ is not committed to git, when you run from the repository root; evaluation files get their own folder so they are not sent with client reports).",
        };
        var reportCommand = new Command(
            "report",
            "Write the evaluator report as an HTML file: for each turn the user, the mode, the audit-log model, the models in the recorded calls with "
            + "each call's tokens, the prompt text where it was stored, and links to the raw trace and log entry, with a summary by model and mode. "
            + "A separate report from the client spend report: it holds user identities and prompts, so keep it out of anything you commit or share.");
        reportCommand.Options.Add(tenantOption);
        reportCommand.Options.Add(vendorOption);
        reportCommand.Options.Add(readSinceOption);
        reportCommand.Options.Add(readUntilOption);
        reportCommand.Options.Add(readUserOption);
        reportCommand.Options.Add(readLabelOption);
        reportCommand.Options.Add(reportOutOption);
        reportCommand.Options.Add(noPromptsOption);
        reportCommand.Options.Add(noLinksOption);
        reportCommand.Options.Add(forceOption);

        reportCommand.SetAction(async (parseResult, cancellationToken) =>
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
                var query = BuildQuery(tenantId, vendor, parseResult, readSinceOption, readUntilOption, readUserOption, readLabelOption);
                var path = parseResult.GetValue(reportOutOption);
                if (string.IsNullOrWhiteSpace(path))
                {
                    path = Path.Combine("artifacts", "evaluation", $"turns-{SafeFileName(tenantId)}-{DateTime.UtcNow:yyyyMMdd-HHmm}.html");
                }

                var force = parseResult.GetValue(forceOption);
                if (File.Exists(path) && !force)
                {
                    AnsiConsole.MarkupLine($"[red]{Markup.Escape(Path.GetFullPath(path))} already exists.[/] Use --force to overwrite it or --out for another file.");
                    return 1;
                }

                var turns = await repository.QueryAsync(query, cancellationToken);
                var (project, linksNote) = await ResolveLinkProjectAsync(scope.ServiceProvider, tenantId, vendor, parseResult.GetValue(noLinksOption), cancellationToken);
                var includePrompts = !parseResult.GetValue(noPromptsOption);

                var filters = new List<string>();
                if (!string.IsNullOrWhiteSpace(query.UserId)) filters.Add($"User: {query.UserId}");
                if (!string.IsNullOrWhiteSpace(query.RunLabel)) filters.Add($"Run label: {query.RunLabel}");

                var html = TurnReportRenderer.Render(new TurnReportData
                {
                    TenantId = tenantId,
                    VendorName = vendor.DisplayName,
                    Since = query.Since!.Value,
                    Until = query.Until!.Value,
                    Turns = turns,
                    GeneratedAt = DateTime.UtcNow,
                    IncludePrompts = includePrompts,
                    TraceLink = project is null ? null : t => GeminiConsoleLinks.TraceUrl(project, t.TraceId),
                    LogLink = project is null ? null : t => GeminiConsoleLinks.LogEntryUrl(project, t.LogInsertId, t.OccurredAt),
                    FilterDescription = filters.Count == 0 ? null : string.Join("; ", filters),
                });

                var fullPath = TurnExportFile.WriteText(path, force, byteOrderMark: false, writer => writer.Write(html));

                var withPrompts = includePrompts ? turns.Count(t => !string.IsNullOrEmpty(t.PromptText)) : 0;
                AnsiConsole.MarkupLine(
                    $"[bold]Meterist[/] — evaluator report for [yellow]{Markup.Escape(tenantId)}[/] / {Markup.Escape(vendor.DisplayName)}, {turns.Count} turn(s), "
                    + $"{Utc(query.Since!.Value)} to {Utc(query.Until!.Value)} UTC, written to {Markup.Escape(fullPath)}.");
                AnsiConsole.MarkupLine(
                    $"  [yellow]The report holds user identities{(withPrompts > 0 ? $" and the prompt text of {withPrompts} turn(s)" : string.Empty)}: keep it out of "
                    + $"anything you commit or share.[/]{Markup.Escape(linksNote)}");
                if (turns.Count > LargeReportTurns)
                {
                    AnsiConsole.MarkupLine(
                        $"  [yellow]This report has {turns.Count:N0} turns, so the file is large and slow to open. A shorter --since/--until window, --user or --run-label makes a smaller one; "
                        + "the dashboard at the top still covers every turn in the file.[/]");
                }

                return 0;
            }
            catch (InvalidOperationException ex)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AnsiConsole.MarkupLine($"[red]The report failed ({Markup.Escape(ex.GetType().Name)}); nothing more is shown because turn data is sensitive. Check the path and its permissions.[/]");
                return 1;
            }
        });

        // ---- turns purge
        var beforeOption = new Option<string?>("--before")
        {
            Description = "Only turns the vendor logged before this time, in UTC: an ISO date or date-time or how long ago (30d). Default: all of the tenant's turns.",
        };
        var textOnlyOption = new Option<bool>("--text-only")
        {
            Description = "Only clear the stored prompt text; keep the turns (user, mode, models, tokens). The least destructive option. "
                + "Not permanent while Google can still return the prompt: a later pull stores it again.",
        };
        var yesOption = new Option<bool>("--yes") { Description = "Do not ask for confirmation" };
        var purgeCommand = new Command(
            "purge",
            "Delete a tenant's stored turns, or with --text-only just clear their prompt text. Says how many turns are affected and asks "
            + "for confirmation first. Deleting cannot be undone, though a later pull can read back whatever Google still holds (30 days).");
        purgeCommand.Options.Add(tenantOption);
        purgeCommand.Options.Add(vendorOption);
        purgeCommand.Options.Add(beforeOption);
        purgeCommand.Options.Add(textOnlyOption);
        purgeCommand.Options.Add(yesOption);

        purgeCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var tenantId = parseResult.GetValue(tenantOption)!;
            var textOnly = parseResult.GetValue(textOnlyOption);
            var (vendor, exit) = ResolveVendor(parseResult.GetValue(vendorOption));
            if (vendor is null)
            {
                return exit;
            }

            using var scope = host.Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<ITurnRepository>();

            try
            {
                // A --before that was given but is blank must not quietly mean "no cutoff": that would purge everything, and a script
                // with an empty variable would do exactly that.
                DateTime? before = null;
                var beforeText = parseResult.GetValue(beforeOption);
                if (beforeText is not null)
                {
                    before = TurnPullWindow.Parse(beforeText, DateTime.UtcNow, "--before");
                }

                var count = await repository.CountForPurgeAsync(tenantId, vendor.Id, before, textOnly, cancellationToken);
                var what = textOnly ? "clear the prompt text of" : "delete";
                var scopeText = before is { } cutoff
                    ? $" logged before {Utc(cutoff)} UTC" + (cutoff > DateTime.UtcNow ? " (a time in the future, so that is every turn)" : string.Empty)
                    : string.Empty;
                if (count == 0)
                {
                    AnsiConsole.MarkupLine(
                        $"[bold]Meterist[/] — nothing to {what}: no matching turns{Markup.Escape(scopeText)} for [yellow]{Markup.Escape(tenantId)}[/] / {Markup.Escape(vendor.DisplayName)}.");
                    return 0;
                }

                AnsiConsole.MarkupLine(
                    $"[bold]Meterist[/] — this will {what} [yellow]{count}[/] turn(s){Markup.Escape(scopeText)} for [yellow]{Markup.Escape(tenantId)}[/] / "
                    + $"{Markup.Escape(vendor.DisplayName)}." + (textOnly ? string.Empty : " It cannot be undone."));

                if (!parseResult.GetValue(yesOption))
                {
                    if (Console.IsInputRedirected)
                    {
                        AnsiConsole.MarkupLine("[red]Not asking for confirmation because input is redirected. Nothing was changed; use --yes to go ahead.[/]");
                        return 1;
                    }

                    if (!AnsiConsole.Confirm("Go ahead?", defaultValue: false))
                    {
                        // Not 0: a script that asked for a purge and did not get one should be able to tell.
                        AnsiConsole.MarkupLine("Nothing was changed.");
                        return 1;
                    }
                }

                var affected = await repository.PurgeAsync(tenantId, vendor.Id, before, textOnly, cancellationToken);
                AnsiConsole.MarkupLine($"  {(textOnly ? "Cleared the prompt text of" : "Deleted")} {affected} turn(s).");
                return 0;
            }
            catch (InvalidOperationException ex)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AnsiConsole.MarkupLine($"[red]The purge failed ({Markup.Escape(ex.GetType().Name)}); nothing more is shown because turn data is sensitive.[/]");
                return 1;
            }
        });

        var turnsCommand = new Command("turns", "Assistant turns for the model-selection evaluation: which model answered which prompt (test tenants)");
        turnsCommand.Subcommands.Add(pullCommand);
        turnsCommand.Subcommands.Add(labelCommand);
        turnsCommand.Subcommands.Add(listCommand);
        turnsCommand.Subcommands.Add(exportCommand);
        turnsCommand.Subcommands.Add(reportCommand);
        turnsCommand.Subcommands.Add(purgeCommand);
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
        AnsiConsole.MarkupLine($"  Read {count} turn(s): {traced} with model-call data, {fetch.UntracedTurns} without.");

        var notes = new List<string>();
        if (fetch.UntracedTurns > 0) notes.Add($"the {fetch.UntracedTurns} without have a log entry (user, mode, model) but no trace with a model-call span was found for them, so their calls and tokens are unknown and shown blank, never as 0");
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

    // The project the console links need, from the tenant's credential. Null (with a note to show) when links are off, not applicable,
    // or the credential cannot give one.
    private static async Task<(string? Project, string Note)> ResolveLinkProjectAsync(
        IServiceProvider services, string tenantId, VendorIdentity vendor, bool noLinks, CancellationToken cancellationToken)
    {
        if (noLinks || vendor.Id != VendorCatalog.GeminiEnterprise.Id)
        {
            return (null, string.Empty);
        }

        try
        {
            var credential = await GeminiCredentialLoader.LoadAsync(services.GetRequiredService<ISecretStore>(), tenantId, cancellationToken);
            return GeminiIdentifiers.IsSafe(credential.DiscoveryEngineProjectId)
                ? (credential.DiscoveryEngineProjectId, string.Empty)
                : (null, " The credential has no usable DiscoveryEngineProjectId, so there are no console links.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException or IOException)
        {
            return (null, " The credential could not be read, so there are no console links.");
        }
    }

    // Counts and model names only: never a prompt. The user is the operator's own data and is shown, as in the other per-user views.
    private static void WriteList(IReadOnlyList<AssistantTurn> turns, string tenantId, VendorIdentity vendor, TurnQuery query, int limit)
    {
        AnsiConsole.MarkupLine(
            $"[bold]Meterist[/] — turns for [yellow]{Markup.Escape(tenantId)}[/] / {Markup.Escape(vendor.DisplayName)}, "
            + $"{Utc(query.Since!.Value)} to {Utc(query.Until!.Value)} UTC");
        if (turns.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No turns are stored for this window.[/] Run turns pull first, or widen --since and --until.");
            return;
        }

        var shown = turns.Count > limit ? turns.Skip(turns.Count - limit).ToList() : turns;
        var table = new Table()
            .AddColumn("Time (UTC)")
            .AddColumn("User")
            .AddColumn("Mode")
            .AddColumn("Audit-log model")
            .AddColumn("Models in recorded calls")
            .AddColumn(new TableColumn("Calls").RightAligned())
            .AddColumn(new TableColumn("Tokens in/out").RightAligned())
            .AddColumn(new TableColumn("Seconds").RightAligned())
            .AddColumn("Run");

        foreach (var turn in shown)
        {
            table.AddRow(
                Markup.Escape(turn.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                Markup.Escape(turn.UserId),
                Markup.Escape(turn.SelectionMode.ToString()),
                Markup.Escape(turn.AuditModel ?? "-"),
                turn.Traced ? Markup.Escape(turn.ModelChain() is { Length: > 0 } chain ? chain : "-") : "[grey]no model-call data[/]",
                turn.Traced ? turn.CallCount.ToString(CultureInfo.InvariantCulture) : "-",
                turn.Traced ? $"{turn.InputTokens.ToString("N0", CultureInfo.InvariantCulture)} / {turn.OutputTokens.ToString("N0", CultureInfo.InvariantCulture)}" : "-",
                turn.DurationMs is { } ms ? (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) : "-",
                Markup.Escape(turn.RunLabel ?? string.Empty));
        }

        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine(
            $"  {turns.Count} turn(s)" + (shown.Count < turns.Count ? $", showing the newest {shown.Count}" : string.Empty)
            + $"; {turns.Count(t => !t.Traced)} with no model-call data (calls and tokens unknown). Prompt text is never shown here: use turns export.");
    }

    private static string SafeFileName(string value) =>
        new string(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    private static string Utc(DateTime value) => value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

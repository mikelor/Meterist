using System.Globalization;
using System.Net;
using System.Text;
using Meterist.Core.Models;

namespace Meterist.Core.Reporting;

/// <summary>Everything the evaluator report shows. The turns carry user identities and, when stored, prompt text.</summary>
public sealed class TurnReportData
{
    public required string TenantId { get; init; }

    public required string VendorName { get; init; }

    public required DateTime Since { get; init; }

    public required DateTime Until { get; init; }

    public required IReadOnlyList<AssistantTurn> Turns { get; init; }

    public required DateTime GeneratedAt { get; init; }

    /// <summary>Show the stored prompt text. When false no prompt appears anywhere in the report.</summary>
    public bool IncludePrompts { get; init; } = true;

    /// <summary>A link to the turn's trace in the vendor's console, or null. Only an <c>https://console.cloud.google.com/</c> address is ever rendered.</summary>
    public Func<AssistantTurn, string?>? TraceLink { get; init; }

    /// <summary>A link to the turn's raw log entry in the vendor's console, or null. Only an <c>https://console.cloud.google.com/</c> address is ever rendered.</summary>
    public Func<AssistantTurn, string?>? LogLink { get; init; }

    /// <summary>A line saying which turns were chosen (a user, a run label), or null.</summary>
    public string? FilterDescription { get; init; }
}

/// <summary>
/// The evaluator's HTML report: for each assistant turn in a window, what was asked (when stored), which mode chose the model, the
/// model the log recorded, the models that ran with the tokens of each call, and links to the raw trace and log entry, plus a summary
/// by model and mode. It is a separate report from the client spend report, because it holds <b>user identities and prompt text</b>:
/// it is written under the git-ignored <c>artifacts/</c> folder, shown with a banner that says so, and never feeds the client report.
/// Everything is HTML-encoded, a prompt included, and a link is only rendered for a Google Cloud console address. Times are UTC.
/// </summary>
public static class TurnReportRenderer
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private const string ConsolePrefix = "https://console.cloud.google.com/";

    private const string ExtraCss = """
        .privacy-banner { border: 2px solid #b3261e; background: #fdecea; color: #410e0b; padding: 0.75rem 1rem; margin: 1rem 0; border-radius: 6px; }
        .prompt { white-space: pre-wrap; word-break: break-word; min-width: 18rem; max-width: 40rem; font-size: 0.85em; }
        .chain { white-space: nowrap; }
        td, th { vertical-align: top; }
        details summary { cursor: pointer; color: #555; }
        details.user-group { margin: 1.25rem 0; border-top: 1px solid #ccc; padding-top: 0.5rem; }
        details.user-group > summary { font-size: 1.05em; color: inherit; }
        """;

    public static string Render(TurnReportData data)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        html.Append("<title>Model selection evaluation — Meterist</title>\n<style>\n").Append(ReportStyles.Css).Append('\n').Append(ExtraCss).Append("\n</style>\n</head>\n<body>\n");
        html.Append("<div class=\"page\">\n\n");

        html.Append("""
              <header class="masthead">
                <div class="masthead-top">
                  <span class="wordmark">Meterist — Model Selection Evaluation</span>
                  <span class="draft-chip">Evaluation data · Not billing</span>
                </div>
                <h1>Which model answered which prompt</h1>

            """);
        html.Append("    <div class=\"masthead-meta\">\n");
        html.Append($"      <span>Tenant: {Encode(data.TenantId)}</span>\n");
        html.Append($"      <span>Vendor: {Encode(data.VendorName)}</span>\n");
        html.Append($"      <span>Window: {Utc(data.Since)} to {Utc(data.Until)} UTC</span>\n");
        if (!string.IsNullOrWhiteSpace(data.FilterDescription))
        {
            html.Append($"      <span>{Encode(data.FilterDescription)}</span>\n");
        }

        html.Append("    </div>\n");
        html.Append($"    <div class=\"generated-at\">Generated {data.GeneratedAt.ToString("MMM d, yyyy 'at' h:mm tt", Culture)} UTC. All times are UTC.</div>\n");
        html.Append("  </header>\n\n");

        html.Append("  <p class=\"privacy-banner\"><b>This report holds user identities");
        html.Append(data.IncludePrompts ? " and the prompt text of the turns below" : string.Empty);
        html.Append(".</b> It is personal data for the evaluation team: keep it under the git-ignored <code>artifacts/</code> folder and do not commit or share it. Responses are never stored by Meterist; use the trace and log links, or your own tools, to see them.</p>\n\n");

        var summary = ModelUsageSummarizer.Summarize(data.TenantId, data.Turns);
        html.Append("  <section>\n    <div class=\"eyebrow\">Summary</div>\n    <h2>Which models answered</h2>\n");
        ModelUsageTables.Append(html, summary);
        AppendRunLabels(html, data.Turns);
        html.Append("  </section>\n\n");

        AppendTurns(html, data);

        html.Append("</div>\n</body>\n</html>\n");
        return html.ToString();
    }

    private static void AppendRunLabels(StringBuilder html, IReadOnlyList<AssistantTurn> turns)
    {
        var labels = turns
            .GroupBy(t => string.IsNullOrWhiteSpace(t.RunLabel) ? null : t.RunLabel)
            .Where(g => g.Key is not null)
            .OrderBy(g => g.Min(t => t.OccurredAt))
            .ToList();
        if (labels.Count == 0)
        {
            return;
        }

        html.Append("    <h4 class=\"vendor-subhead\">Run labels</h4>\n    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>Run</th><th class=\"figure\">Turns</th><th>From (UTC)</th><th>To (UTC)</th></tr>\n        </thead>\n        <tbody>\n");
        foreach (var group in labels)
        {
            html.Append($"          <tr><th scope=\"row\">{Encode(group.Key!)}</th><td class=\"figure tabular\">{group.Count().ToString("N0", Culture)}</td><td>{Utc(group.Min(t => t.OccurredAt))}</td><td>{Utc(group.Max(t => t.OccurredAt))}</td></tr>\n");
        }

        var unlabelled = turns.Count(t => string.IsNullOrWhiteSpace(t.RunLabel));
        if (unlabelled > 0)
        {
            html.Append($"          <tr><th scope=\"row\"><i>no label</i></th><td class=\"figure tabular\">{unlabelled.ToString("N0", Culture)}</td><td></td><td></td></tr>\n");
        }

        html.Append("        </tbody>\n      </table>\n    </div>\n");
    }

    /// <summary>With more turns than this the per-user groups start collapsed, so a large report opens quickly; the index links to each user.</summary>
    private const int OpenGroupsUpTo = 500;

    private const string UnknownUser = "(unknown)";

    private static void AppendTurns(StringBuilder html, TurnReportData data)
    {
        html.Append("  <section>\n    <div class=\"eyebrow\">The turns</div>\n    <h2>Each prompt and the models that answered it</h2>\n");
        html.Append("    <p class=\"audit-intro\">Grouped by user, then by day (UTC), oldest first within each day. <b>Logged model</b> is what the vendor's audit log recorded for the turn; <b>Models that ran</b> are the model calls in the trace, in order, with each call's input and output tokens. On an Auto turn the two can differ. A turn with no trace shows <i>no trace</i>: its calls and tokens are unknown, not zero.</p>\n");

        if (data.Turns.Count == 0)
        {
            html.Append("    <p class=\"small-note\">No turns are stored for this window.</p>\n  </section>\n\n");
            return;
        }

        if (data.IncludePrompts && data.Turns.All(t => string.IsNullOrEmpty(t.PromptText)))
        {
            html.Append("    <p class=\"small-note\">No prompt text is stored for any of these turns. Prompts are kept only when the tenant's credential has <code>PromptCapture</code> on at the time of the pull (test tenants only); pull the window again after turning it on to fill them in.</p>\n");
        }

        var users = data.Turns
            .GroupBy(t => string.IsNullOrWhiteSpace(t.UserId) ? UnknownUser : t.UserId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key == UnknownUser ? 1 : 0)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AppendUserIndex(html, users);

        var open = data.Turns.Count <= OpenGroupsUpTo ? " open" : string.Empty;
        for (var i = 0; i < users.Count; i++)
        {
            var turns = users[i].ToList();
            var conversations = NumberConversations(turns);
            var days = turns
                .GroupBy(t => DateOnly.FromDateTime(t.OccurredAt))
                .OrderBy(g => g.Key)
                .ToList();

            html.Append($"    <details class=\"user-group\" id=\"user-{(i + 1).ToString(Culture)}\"{open}>\n");
            html.Append($"      <summary><b>{Encode(users[i].Key)}</b> &mdash; {turns.Count.ToString("N0", Culture)} turn(s) on {days.Count.ToString("N0", Culture)} day(s){(conversations.Count > 0 ? $" in {conversations.Count.ToString("N0", Culture)} conversation(s)" : string.Empty)}</summary>\n");

            foreach (var day in days)
            {
                var dayTurns = day.OrderBy(t => t.OccurredAt).ThenBy(t => t.TraceId, StringComparer.Ordinal).ToList();
                html.Append($"      <h4 class=\"vendor-subhead\">{Encode(day.Key.ToString("yyyy-MM-dd", Culture))} &mdash; {dayTurns.Count.ToString("N0", Culture)} turn(s)</h4>\n");
                html.Append("      <div class=\"table-scroll\">\n        <table>\n          <thead>\n            <tr>\n              <th>Time (UTC)</th>\n              <th>Conversation</th>\n              <th>Mode</th>\n              <th>Logged model</th>\n              <th>Models that ran</th>\n              <th class=\"figure\">Tokens in / out</th>\n              <th class=\"figure\">Seconds</th>\n              <th>State</th>\n              <th>Run</th>\n              <th>Prompt</th>\n              <th>Raw records</th>\n            </tr>\n          </thead>\n          <tbody>\n");
                foreach (var turn in dayTurns)
                {
                    AppendTurnRow(html, turn, data, conversations);
                }

                html.Append("          </tbody>\n        </table>\n      </div>\n");
            }

            html.Append("    </details>\n");
        }

        html.Append("  </section>\n\n");
    }

    private static void AppendUserIndex(StringBuilder html, IReadOnlyList<IGrouping<string, AssistantTurn>> users)
    {
        html.Append("    <h4 class=\"vendor-subhead\">Users</h4>\n    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>User</th><th class=\"figure\">Turns</th><th class=\"figure\">Days</th><th class=\"figure\">Conversations</th><th>First (UTC)</th><th>Last (UTC)</th></tr>\n        </thead>\n        <tbody>\n");
        for (var i = 0; i < users.Count; i++)
        {
            var turns = users[i];
            html.Append(
                $"          <tr><th scope=\"row\"><a href=\"#user-{(i + 1).ToString(Culture)}\">{Encode(users[i].Key)}</a></th>"
                + $"<td class=\"figure tabular\">{turns.Count().ToString("N0", Culture)}</td>"
                + $"<td class=\"figure tabular\">{turns.Select(t => DateOnly.FromDateTime(t.OccurredAt)).Distinct().Count().ToString("N0", Culture)}</td>"
                + $"<td class=\"figure tabular\">{(NumberConversations(turns.ToList()).Count is var c and > 0 ? c.ToString("N0", Culture) : "-")}</td>"
                + $"<td>{Utc(turns.Min(t => t.OccurredAt))}</td><td>{Utc(turns.Max(t => t.OccurredAt))}</td></tr>\n");
        }

        html.Append("        </tbody>\n      </table>\n    </div>\n");
    }

    // A user's conversations, numbered C1, C2, ... by the time of their first turn, so a short label is never ambiguous the way a cut-off id could be.
    private static Dictionary<string, string> NumberConversations(IReadOnlyList<AssistantTurn> turns)
    {
        var numbered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in turns
            .Where(t => !string.IsNullOrEmpty(t.ConversationId))
            .GroupBy(t => t.ConversationId!, StringComparer.Ordinal)
            .OrderBy(g => g.Min(t => t.OccurredAt))
            .ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            numbered[group.Key] = "C" + (numbered.Count + 1).ToString(Culture);
        }

        return numbered;
    }

    private static void AppendTurnRow(StringBuilder html, AssistantTurn turn, TurnReportData data, IReadOnlyDictionary<string, string> conversations)
    {
        html.Append("            <tr>\n");
        html.Append($"              <td class=\"tabular\">{Encode(turn.OccurredAt.ToString("HH:mm:ss", Culture))}</td>\n");
        html.Append(turn.ConversationId is { } conversation && conversations.TryGetValue(conversation, out var label)
            ? $"              <td title=\"{Encode(conversation)}\">{Encode(label)}</td>\n"
            : "              <td><span class=\"muted-dash\">-</span></td>\n");
        html.Append($"              <td>{Encode(turn.SelectionMode.ToString())}</td>\n");
        html.Append($"              <td>{Encode(turn.AuditModel ?? "-")}{(turn.RequestedModel is { } req ? $"<br><span class=\"muted-dash\">asked for {Encode(req)}</span>" : string.Empty)}</td>\n");
        html.Append($"              <td class=\"chain\">{Chain(turn)}</td>\n");
        html.Append(turn.Traced
            ? $"              <td class=\"figure tabular\">{turn.InputTokens.ToString("N0", Culture)} / {turn.OutputTokens.ToString("N0", Culture)}</td>\n"
            : "              <td class=\"figure\">-</td>\n");
        html.Append($"              <td class=\"figure tabular\">{(turn.DurationMs is { } ms ? (ms / 1000.0).ToString("0.0", Culture) : "-")}</td>\n");
        html.Append($"              <td>{Encode(turn.AnswerState ?? "-")}</td>\n");
        html.Append($"              <td>{Encode(turn.RunLabel ?? string.Empty)}</td>\n");
        html.Append("              <td>").Append(PromptCell(turn, data.IncludePrompts)).Append("</td>\n");
        html.Append("              <td>").Append(Links(turn, data)).Append("</td>\n");
        html.Append("            </tr>\n");
    }

    // How a call ended is shown only when it did not simply stop, since a plain "stop" on every call is noise; the CSV has every one.
    private static string Ended(AssistantTurnStep step) =>
        string.IsNullOrEmpty(step.FinishReason) || string.Equals(step.FinishReason, "stop", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $", ended: {Encode(step.FinishReason)}";

    private static string Chain(AssistantTurn turn)
    {
        if (!turn.Traced)
        {
            return "<span class=\"muted-dash\">no trace</span>";
        }

        var calls = turn.Steps.Where(s => s.Kind == TurnStepKind.GenerateContent).OrderBy(s => s.Ordinal).ToList();
        var chain = calls.Count == 0
            ? "<span class=\"muted-dash\">no model call</span>"
            : string.Join(" &rarr; ", calls.Select(s =>
                Encode(s.Name) + (s.InputTokens is { } i && s.OutputTokens is { } o
                    ? $" <span class=\"muted-dash\">({i.ToString("N0", Culture)}/{o.ToString("N0", Culture)}{Ended(s)})</span>"
                    : string.Empty)));

        var others = turn.Steps.Where(s => s.Kind != TurnStepKind.GenerateContent).OrderBy(s => s.Ordinal).ToList();
        if (others.Count == 0)
        {
            return chain;
        }

        return chain
            + $"<details><summary>{others.Count.ToString(Culture)} other step(s)</summary>"
            + string.Join("<br>", others.Select(s => Encode($"{s.Kind}: {s.Name}")))
            + "</details>";
    }

    private static string PromptCell(AssistantTurn turn, bool includePrompts)
    {
        if (!includePrompts)
        {
            return "<span class=\"muted-dash\">hidden</span>";
        }

        return string.IsNullOrEmpty(turn.PromptText)
            ? "<span class=\"muted-dash\">not stored</span>"
            : $"<div class=\"prompt\">{Encode(turn.PromptText)}</div>";
    }

    private static string Links(AssistantTurn turn, TurnReportData data)
    {
        var parts = new List<string>();
        if (SafeLink(data.TraceLink?.Invoke(turn)) is { } trace)
        {
            parts.Add($"<a href=\"{Encode(trace)}\" target=\"_blank\" rel=\"noopener noreferrer\">trace</a>");
        }

        if (SafeLink(data.LogLink?.Invoke(turn)) is { } log)
        {
            parts.Add($"<a href=\"{Encode(log)}\" target=\"_blank\" rel=\"noopener noreferrer\">log entry</a>");
        }

        return parts.Count == 0 ? "<span class=\"muted-dash\">-</span>" : string.Join(" · ", parts);
    }

    // A link goes into the page only if it is a Google Cloud console address: nothing else a source could hand back is trusted as a URL.
    private static string? SafeLink(string? url) =>
        url is not null && url.StartsWith(ConsolePrefix, StringComparison.Ordinal) && Uri.IsWellFormedUriString(url, UriKind.Absolute) ? url : null;

    private static string Utc(DateTime value) => value.ToString("yyyy-MM-dd HH:mm", Culture);

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}

using System.Globalization;
using Meterist.Core.Models;

namespace Meterist.Core.Reporting;

/// <summary>What a turn export includes.</summary>
public sealed class TurnCsvOptions
{
    /// <summary>Write the stored prompt text. When false the prompt column is left empty for every turn.</summary>
    public bool IncludePrompts { get; init; } = true;

    /// <summary>A link to the turn's trace in the vendor's console, or null. Built when the file is written, never stored.</summary>
    public Func<AssistantTurn, string?>? TraceLink { get; init; }

    /// <summary>A link to the turn's raw log entry in the vendor's console, or null. Built when the file is written, never stored.</summary>
    public Func<AssistantTurn, string?>? LogLink { get; init; }
}

/// <summary>
/// Writes turns as CSV for evaluators to open in a spreadsheet. The file holds user identities and, when included, prompt text: it is
/// meant for the operator and is never a place a prompt is allowed to go unmarked, so callers warn when they write one. Cells are
/// escaped as CSV requires, and a cell that a spreadsheet would read as a formula (it starts with <c>=</c>, <c>+</c>, <c>-</c>,
/// <c>@</c>, a tab or a carriage return) is prefixed with an apostrophe so prompt text cannot run as one.
/// </summary>
public static class TurnCsvWriter
{
    public static readonly IReadOnlyList<string> Header =
    [
        "time_utc", "trace_id", "user", "selection_mode", "requested_model", "audit_model", "answer_state", "run_label", "traced",
        "calls", "input_tokens", "output_tokens", "cache_read_input_tokens", "reasoning_output_tokens", "duration_ms", "model_chain", "steps", "session_id", "prompt_chars", "prompt",
        "trace_link", "log_link",
    ];

    /// <summary>Writes the header and one row per turn, in the order given, and returns the number of turns written.</summary>
    public static int Write(TextWriter writer, IEnumerable<AssistantTurn> turns, TurnCsvOptions options)
    {
        WriteRow(writer, Header);
        var count = 0;
        foreach (var turn in turns)
        {
            // Calls and tokens are blank, not 0, when there is no trace: they are unknown.
            string Number(long value) => turn.Traced ? value.ToString(CultureInfo.InvariantCulture) : string.Empty;

            WriteRow(writer,
            [
                turn.OccurredAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                turn.TraceId,
                turn.UserId,
                turn.SelectionMode.ToString(),
                turn.RequestedModel ?? string.Empty,
                turn.AuditModel ?? string.Empty,
                turn.AnswerState ?? string.Empty,
                turn.RunLabel ?? string.Empty,
                turn.Traced ? "true" : "false",
                Number(turn.CallCount),
                Number(turn.InputTokens),
                Number(turn.OutputTokens),
                turn.Traced ? turn.CacheReadInputTokens()?.ToString(CultureInfo.InvariantCulture) ?? string.Empty : string.Empty,
                turn.Traced ? turn.ReasoningOutputTokens()?.ToString(CultureInfo.InvariantCulture) ?? string.Empty : string.Empty,
                turn.DurationMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                turn.ModelChain(),
                turn.StepList(),
                turn.SessionId ?? string.Empty,
                turn.PromptCharCount.ToString(CultureInfo.InvariantCulture),
                options.IncludePrompts ? turn.PromptText ?? string.Empty : string.Empty,
                options.TraceLink?.Invoke(turn) ?? string.Empty,
                options.LogLink?.Invoke(turn) ?? string.Empty,
            ],
            numeric: true);
            count++;
        }

        return count;
    }

    /// <summary>One cell, escaped for CSV and made safe against being read as a spreadsheet formula.</summary>
    public static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var text = value;
        if (text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        return text.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    // Columns that hold a count: written as they are when they are a plain non-negative whole number, so a number is never
    // mistaken for text, and escaped like any other cell when it is not.
    private static readonly HashSet<int> NumericColumns = [9, 10, 11, 12, 16];

    private static void WriteRow(TextWriter writer, IReadOnlyList<string> cells, bool numeric = false)
    {
        writer.Write(string.Join(',', cells.Select((c, i) =>
            numeric && NumericColumns.Contains(i) && c.Length > 0 && c.All(char.IsAsciiDigit) ? c : Cell(c))));
        writer.Write("\r\n");
    }
}

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meterist.Core.Http;
using Meterist.Core.Models;
using Microsoft.Extensions.Logging;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// Real <see cref="IGeminiTraceRepository"/>, against Cloud Trace v1 <c>GET /v1/projects/{project}/traces</c> with the tenant's
/// service account, <c>view=COMPLETE</c>, <c>pageSize=100</c> and <c>filter=span:generate_content</c>. A turn's spans are
/// <c>AssistantService/StreamAssist</c> (root), <c>invoke_agent core_assistant</c>, one <c>generate_content &lt;model&gt;</c> per model call, and
/// <c>execute_tool</c>, <c>invoke_connector</c> and <c>DiscoverySearchService/Search</c> steps (see docs/vendor-integration-reference.md,
/// "User-activity log and Cloud Trace"). Not yet run against a live project.
/// <para>
/// <b>Privacy.</b> The response is parsed with <see cref="JsonDocument"/> and only an allowlist is copied out: span names, times
/// and, on model calls, <c>gen_ai.request.model</c> and the two token counts. <c>cloud.resource.id</c> is read only to tell which app a
/// trace belongs to, and is not kept. Every other label, which can carry content, is never read. Every request is marked sensitive,
/// the HTTP client factory's request logging is removed, and nothing from a body, a page token or an error response reaches a
/// log line or an exception message.
/// </para>
/// </summary>
public sealed partial class HttpGeminiTraceRepository : IGeminiTraceRepository
{
    /// <summary>Traces are kept 30 days, so a wider window could not be read anyway.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);

    public const string RootSpanName = "AssistantService/StreamAssist";

    // View COMPLETE returns every span with every label, so a page is large. Cloud Trace documents no maximum, and whether a page of 100 arrives
    // inside the standard resilience handler's attempt timeout is untested against a live project; the loop follows whatever the server returns.
    private const int PageSize = 100;

    // Backstop against a token loop. Reaching it throws rather than returning what was read so far.
    private const int MaxPages = 5000;

    private const int MaxNameLength = 256;

    private const string DefaultHost = "https://cloudtrace.googleapis.com/";

    private readonly HttpClient _client;
    private readonly IGeminiAccessTokenProvider _tokens;
    private readonly ILogger<HttpGeminiTraceRepository> _logger;
    private readonly GeminiReadPacing _pacing;

    public HttpGeminiTraceRepository(
        HttpClient client, IGeminiAccessTokenProvider tokens, ILogger<HttpGeminiTraceRepository> logger, GeminiReadPacing? pacing = null)
    {
        _client = client;
        _tokens = tokens;
        _logger = logger;
        _pacing = pacing ?? GeminiReadPacing.ForTraces;
    }

    public async Task<TraceReadResult> ListTurnTracesAsync(
        GeminiCredential credential, DateTime since, DateTime until, CancellationToken cancellationToken = default)
    {
        if (!credential.HasTurnSettings)
        {
            throw new InvalidOperationException(
                "The Gemini credential has no DiscoveryEngineProjectId and AppId, so turn capture is not set up (see the user guide).");
        }

        var project = GeminiIdentifiers.RequireSafe(credential.DiscoveryEngineProjectId, nameof(GeminiCredential.DiscoveryEngineProjectId));
        var app = GeminiIdentifiers.RequireSafe(credential.AppId, nameof(GeminiCredential.AppId));

        var from = ToUtc(since);
        var to = ToUtc(until);
        if (to <= from)
        {
            throw new ArgumentException("The end of the window must be after its start.", nameof(until));
        }

        if (to - from > MaxWindow)
        {
            throw new ArgumentException(
                $"The window is longer than {MaxWindow.TotalDays:0} days, which is how long traces are kept.", nameof(until));
        }

        var baseAddress = _client.BaseAddress ?? new Uri(DefaultHost);
        var path = $"v1/projects/{project}/traces?view=COMPLETE&pageSize={PageSize}"
            + $"&startTime={Uri.EscapeDataString(Timestamp(from))}&endTime={Uri.EscapeDataString(Timestamp(to))}"
            + $"&filter={Uri.EscapeDataString("span:generate_content")}";
        var token = await _tokens.GetAccessTokenAsync(credential, cancellationToken).ConfigureAwait(false);

        var traces = new List<TurnTrace>();
        var otherApp = 0;
        var skipped = 0;
        string? pageToken = null;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        var sender = new PacedPageSender(_client, _pacing, _logger, "Cloud Trace");

        for (var pageIndex = 0; pageIndex < MaxPages; pageIndex++)
        {
            var url = new Uri(baseAddress, path + (pageToken is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}"));

            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.MarkSensitive();
                return request;
            }

            // Deliberately not the URL: after the first page it carries a page token.
            _logger.LogDebug("Reading Gemini Enterprise turn traces, page {Page}.", pageIndex + 1);

            using var response = await sender.SendAsync(CreateRequest, pageIndex + 1, cancellationToken).ConfigureAwait(false);
            ThrowIfNotSuccess(response, _pacing.MaxQuotaRetries);

            // Span labels can hold raw control characters, which are not legal inside a JSON string.
            var body = CleanControlCharacters(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            string? next;
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("Not an object.");
                }

                if (root.TryGetProperty("traces", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in list.EnumerateArray())
                    {
                        var trace = TryMap(element, app, out var isOtherApp);
                        if (isOtherApp)
                        {
                            otherApp++;
                        }
                        else if (trace is null)
                        {
                            skipped++;
                        }
                        else
                        {
                            traces.Add(trace);
                        }
                    }
                }

                next = root.TryGetProperty("nextPageToken", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
                    ? tokenElement.GetString()
                    : null;
            }
            catch (JsonException)
            {
                // The message must not carry the body.
                throw new InvalidOperationException(
                    "The Cloud Trace response was not a valid trace list; refusing to return a partial window.");
            }

            if (string.IsNullOrEmpty(next))
            {
                // startTime and endTime are inclusive and match traces that overlap the window, so one trace can come back twice.
                var unique = traces
                    .GroupBy(t => t.TraceId, StringComparer.Ordinal)
                    .Select(g => g.OrderByDescending(t => t.Steps.Count).First())
                    .ToList();
                _logger.LogDebug("Read {Count} turn traces ({Other} for other apps, {Skipped} skipped).", unique.Count, otherApp, skipped);
                return new TraceReadResult { Traces = unique, OtherAppTraces = otherApp, SkippedTraces = skipped };
            }

            if (string.IsNullOrWhiteSpace(next))
            {
                throw new InvalidOperationException("Cloud Trace gave a blank page token; refusing to return a partial window.");
            }

            if (!seenTokens.Add(next))
            {
                throw new InvalidOperationException("Cloud Trace repeated a page token; refusing to loop.");
            }

            pageToken = next;
        }

        throw new InvalidOperationException($"The Cloud Trace read was still paginating after {MaxPages} pages; refusing to return a partial window.");
    }

    /// <summary>
    /// Reduces one trace. Returns null (with <paramref name="otherApp"/> false) when it has no trace ID, and null with
    /// <paramref name="otherApp"/> true when its spans name a different app than <paramref name="configuredApp"/>. A trace whose
    /// spans name no app at all is kept: the join to the audit log decides whether it is a turn of this app.
    /// </summary>
    public static TurnTrace? TryMap(JsonElement trace, string configuredApp, out bool otherApp)
    {
        otherApp = false;
        if (trace.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // The id is later used as a key, in a link and in a 128-character column, so only a plain id is accepted.
        var traceId = Str(trace, "traceId")?.Trim();
        if (!GeminiIdentifiers.IsSafe(traceId))
        {
            return null;
        }

        var steps = new List<(int Index, TraceStep Step)>();
        var conversationIds = new List<(DateTime? Start, string Id)>();
        var namedApps = new HashSet<string>(StringComparer.Ordinal);
        DateTime? rootStart = null;
        long? rootDuration = null;
        var haveRoot = false;
        DateTime? earliest = null;

        if (trace.TryGetProperty("spans", out var spans) && spans.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var span in spans.EnumerateArray())
            {
                if (span.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = Str(span, "name") ?? string.Empty;
                var start = ParseTime(Str(span, "startTime"));
                var end = ParseTime(Str(span, "endTime"));
                long? duration = start is not null && end is not null && end >= start ? (long)(end.Value - start.Value).TotalMilliseconds : null;

                if (start is not null && (earliest is null || start < earliest))
                {
                    earliest = start;
                }

                // Read only to learn which app the trace belongs to; not kept.
                if (Label(span, "cloud.resource.id") is { } resource && EngineInResource().Match(resource) is { Success: true } engine)
                {
                    namedApps.Add(engine.Groups["e"].Value);
                }

                if (string.Equals(name, RootSpanName, StringComparison.Ordinal))
                {
                    // More than one root is unexpected; the earliest one speaks for the turn, with its own start and length together.
                    if (!haveRoot || (start is not null && (rootStart is null || start < rootStart)))
                    {
                        rootStart = start;
                        rootDuration = duration;
                        haveRoot = true;
                    }

                    continue;
                }

                var step = Classify(span, name, start, duration);
                if (step is not null)
                {
                    steps.Add((index++, step));
                }

                // The conversation id is read from the model calls only (where the live check saw it) and only if it is a plain id.
                if (step?.Kind == TurnStepKind.GenerateContent && Label(span, "gen_ai.conversation.id")?.Trim() is { } conversation
                    && GeminiIdentifiers.IsSafe(conversation))
                {
                    conversationIds.Add((start, conversation));
                }
            }
        }

        if (namedApps.Count > 0 && !namedApps.Contains(configuredApp))
        {
            otherApp = true;
            return null;
        }

        // Cloud Trace does not promise an order for spans, and parallel calls can start at the same moment. Ties are broken by what
        // the step is, so the same trace read twice always gives the same ordinals and a re-read is not mistaken for a change.
        var ordered = steps
            .OrderBy(s => s.Step.StartedAt is null ? 1 : 0)
            .ThenBy(s => s.Step.StartedAt)
            .ThenBy(s => (int)s.Step.Kind)
            .ThenBy(s => s.Step.Name, StringComparer.Ordinal)
            .ThenBy(s => s.Step.DurationMs ?? -1)
            .ThenBy(s => s.Step.InputTokens ?? -1)
            .ThenBy(s => s.Step.OutputTokens ?? -1)
            .ThenBy(s => s.Step.FinishReason, StringComparer.Ordinal)
            .ThenBy(s => s.Index)
            .Select(s => s.Step)
            .ToList();

        // If the calls disagree (not expected) the earliest call's id speaks for the turn, ties broken by the id, so a re-read is stable.
        var conversationId = conversationIds
            .OrderBy(c => c.Start is null ? 1 : 0)
            .ThenBy(c => c.Start)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .Select(c => c.Id)
            .FirstOrDefault();

        return new TurnTrace
        {
            TraceId = traceId!,
            ConversationId = conversationId,
            StartedAt = rootStart ?? earliest,
            DurationMs = rootDuration,
            Steps = ordered,
        };
    }

    private static TraceStep? Classify(JsonElement span, string name, DateTime? start, long? duration)
    {
        if (name.StartsWith("generate_content", StringComparison.Ordinal))
        {
            var model = Label(span, "gen_ai.request.model");
            if (string.IsNullOrWhiteSpace(model) && name.StartsWith("generate_content ", StringComparison.Ordinal))
            {
                // Only "generate_content <model>" names a model; a span like "generate_content_stream" without the label does not.
                model = name["generate_content ".Length..].Trim();
            }

            return new TraceStep
            {
                Kind = TurnStepKind.GenerateContent,
                Name = Truncate(string.IsNullOrWhiteSpace(model) ? "unknown" : model.Trim()),
                StartedAt = start,
                DurationMs = duration,
                InputTokens = LabelCount(span, "gen_ai.usage.input_tokens"),
                OutputTokens = LabelCount(span, "gen_ai.usage.output_tokens"),
                FinishReason = NormalizeFinishReason(Label(span, "gen_ai.response.finish_reasons")),
            };
        }

        var kind = name.StartsWith("execute_tool", StringComparison.Ordinal) ? TurnStepKind.ExecuteTool
            : name.StartsWith("invoke_connector", StringComparison.Ordinal) ? TurnStepKind.InvokeConnector
            : name.StartsWith("DiscoverySearchService/Search", StringComparison.Ordinal) ? TurnStepKind.Search
            : (TurnStepKind?)null;

        // The root and the agent-invocation spans only frame the turn; anything else this version does not know is not a step.
        return kind is null
            ? null
            : new TraceStep { Kind = kind.Value, Name = Truncate(name.Trim()), StartedAt = start, DurationMs = duration };
    }

    /// <summary>Replaces every raw control character with a space. They are not legal inside JSON strings and do occur in span labels.</summary>
    public static string CleanControlCharacters(string value)
    {
        if (!value.AsSpan().ContainsAnyInRange('\0', '\u001f'))
        {
            return value;
        }

        return string.Create(value.Length, value, static (buffer, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                buffer[i] = source[i] < ' ' ? ' ' : source[i];
            }
        });
    }

    private static string Truncate(string value)
    {
        if (value.Length <= MaxNameLength)
        {
            return value;
        }

        // Do not cut a surrogate pair in half.
        var length = char.IsHighSurrogate(value[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
        return value[..length];
    }

    private static string Timestamp(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    private static DateTime? ParseTime(string? value) =>
        DateTimeOffset.TryParse(
            value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // Only ever called with a label name from the allowlist above.
    private static string? Label(JsonElement span, string label) =>
        span.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object
        && labels.TryGetProperty(label, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Reduces the finish-reason label (a word such as <c>stop</c>, or a list such as <c>["stop"]</c>) to a short plain word, or several joined by a
    /// comma. Anything longer than 64 characters or with a character outside letters, digits and <c>_ . : -</c> is not kept, so a label that held
    /// something else could never reach the database.
    /// </summary>
    public static string? NormalizeFinishReason(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (text.StartsWith('['))
        {
            try
            {
                using var list = JsonDocument.Parse(text);
                if (list.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var words = list.RootElement.EnumerateArray()
                    .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()?.Trim() : null)
                    .Where(w => !string.IsNullOrEmpty(w))
                    .ToList();
                text = string.Join(",", words);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return text.Length is > 0 and <= 64 && FinishReasonText().IsMatch(text) ? text : null;
    }

    [GeneratedRegex("^[A-Za-z0-9_.:,-]+\\z")]
    private static partial Regex FinishReasonText();

    private static long? LabelCount(JsonElement span, string label)
    {
        if (!span.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Object
            || !labels.TryGetProperty(label, out var value))
        {
            return null;
        }

        long parsed;
        var ok = value.ValueKind switch
        {
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out parsed),
            JsonValueKind.Number => value.TryGetInt64(out parsed),
            _ => (parsed = 0) != 0,
        };

        // A fractional, negative or unreadable count is no count, never a rounded or guessed one.
        return ok && parsed >= 0 ? parsed : null;
    }

    private static void ThrowIfNotSuccess(HttpResponseMessage response, int quotaRetries)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException(
                $"The Cloud Trace read was still over its request quota (429) after waiting and trying again {quotaRetries} times. "
                + "Nothing was stored. Try again in a few minutes, or read a shorter window.");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                $"The Cloud Trace read returned {(int)response.StatusCode}. The service account needs to be able to read traces on the "
                + "project (probably roles/cloudtrace.user; unconfirmed), the Cloud Trace API must be enabled there, and the access token "
                + "must not have expired during a long read.");
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            throw new InvalidOperationException(
                $"The Cloud Trace read returned {(int)response.StatusCode}. Check DiscoveryEngineProjectId in the credential; a 400 can "
                + "also mean the window or filter was rejected.");
        }

        response.EnsureSuccessStatusCode();
    }

    [GeneratedRegex("/engines/(?<e>[^/]+)")]
    private static partial Regex EngineInResource();
}

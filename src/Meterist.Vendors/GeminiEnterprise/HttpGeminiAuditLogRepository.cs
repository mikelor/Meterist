using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meterist.Core.Http;
using Meterist.Core.Models;
using Microsoft.Extensions.Logging;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// Real <see cref="IGeminiAuditLogRepository"/>, against Cloud Logging's <c>POST /v2/entries:list</c> with the tenant's service
/// account, reading the <c>gemini_enterprise_user_activity</c> log where <c>jsonPayload.logMetadata.methodName</c> is
/// <c>StreamAssist</c> (one entry per assistant turn) for the credential's app. Field paths were checked against real entries by
/// the owner's manual spike (see docs/vendor-integration-reference.md, "User-activity log and Cloud Trace"); this client has not
/// been run against a live project.
/// <para>
/// <b>Privacy.</b> The response is parsed with <see cref="JsonDocument"/> and only an allowlist of fields is copied out. The
/// response text (<c>jsonPayload.serviceTextReply</c>) is read for one thing, its <b>length</b>, which is kept as a number
/// (<see cref="AuditTurnEntry.ReplyCharCount"/>); the text itself is dropped at once and there is no property that could hold it. The prompt is read only
/// when the credential's <c>PromptCapture</c> is on, and is never logged. Every request is marked sensitive, the request logging
/// of the HTTP client factory is removed, and nothing from a body, a filter or a page token reaches a log line or an error message.
/// </para>
/// </summary>
public sealed partial class HttpGeminiAuditLogRepository : IGeminiAuditLogRepository
{
    /// <summary>The log's id inside <c>projects/{project}/logs/</c>, URL-encoded as Cloud Logging writes it.</summary>
    public const string LogId = "discoveryengine.googleapis.com%2Fgemini_enterprise_user_activity";

    /// <summary>Traces and default-bucket logs are kept 30 days, so a wider window could not be read anyway.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);

    // Each entry can carry the prompt and the response, so pages are kept small enough to arrive inside the standard resilience handler's attempt timeout.
    private const int PageSize = 100;

    // Backstop against a token loop. Reaching it throws rather than returning what was read so far.
    private const int MaxPages = 2000;

    private const string ElidedMarker = "<elided>";

    private const string DefaultHost = "https://logging.googleapis.com/";

    private readonly HttpClient _client;
    private readonly IGeminiAccessTokenProvider _tokens;
    private readonly ILogger<HttpGeminiAuditLogRepository> _logger;
    private readonly GeminiReadPacing _pacing;

    public HttpGeminiAuditLogRepository(
        HttpClient client, IGeminiAccessTokenProvider tokens, ILogger<HttpGeminiAuditLogRepository> logger, GeminiReadPacing? pacing = null)
    {
        _client = client;
        _tokens = tokens;
        _logger = logger;
        _pacing = pacing ?? GeminiReadPacing.ForAuditLog;
    }

    public async Task<AuditLogReadResult> ListTurnEntriesAsync(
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
                $"The window is longer than {MaxWindow.TotalDays:0} days, which is how long the logs are kept.", nameof(until));
        }

        var filter = BuildFilter(project, app, from, to);
        var baseAddress = _client.BaseAddress ?? new Uri(DefaultHost);
        var token = await _tokens.GetAccessTokenAsync(credential, cancellationToken).ConfigureAwait(false);

        var entries = new List<AuditTurnEntry>();
        var skipped = 0;
        string? pageToken = null;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        var sender = new PacedPageSender(_client, _pacing, _logger, "Cloud Logging");

        for (var pageIndex = 0; pageIndex < MaxPages; pageIndex++)
        {
            var payload = new Dictionary<string, object>
            {
                ["resourceNames"] = new[] { $"projects/{project}" },
                ["filter"] = filter,
                ["orderBy"] = "timestamp asc",
                ["pageSize"] = PageSize,
            };
            if (pageToken is not null)
            {
                payload["pageToken"] = pageToken;
            }

            var json = JsonSerializer.Serialize(payload);
            HttpRequestMessage CreateRequest()
            {
                var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseAddress, "v2/entries:list"))
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.MarkSensitive();
                return request;
            }

            // Deliberately neither the filter nor the page token: the filter names the app and the token may encode a position in a log of people.
            _logger.LogDebug("Reading Gemini Enterprise assistant-turn log entries, page {Page}.", pageIndex + 1);

            using var response = await sender.SendAsync(CreateRequest, pageIndex + 1, cancellationToken).ConfigureAwait(false);
            ThrowIfNotSuccess(response, _pacing.MaxQuotaRetries);

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string? next;
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("Not an object.");
                }

                if (root.TryGetProperty("entries", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in list.EnumerateArray())
                    {
                        var entry = TryMap(element, app, credential.PromptCapture);
                        if (entry is null)
                        {
                            skipped++;
                        }
                        else
                        {
                            entries.Add(entry);
                        }
                    }
                }

                next = root.TryGetProperty("nextPageToken", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
                    ? tokenElement.GetString()
                    : null;
            }
            catch (JsonException)
            {
                // The message must not carry the body: it holds user identities and possibly prompts.
                throw new InvalidOperationException(
                    "The Cloud Logging response was not a valid entry list; refusing to return a partial window.");
            }

            if (string.IsNullOrEmpty(next))
            {
                _logger.LogDebug("Read {Count} assistant-turn log entries ({Skipped} skipped).", entries.Count, skipped);
                return new AuditLogReadResult { Entries = entries, SkippedEntries = skipped };
            }

            if (string.IsNullOrWhiteSpace(next))
            {
                throw new InvalidOperationException("Cloud Logging gave a blank page token; refusing to return a partial window.");
            }

            if (!seenTokens.Add(next))
            {
                throw new InvalidOperationException("Cloud Logging repeated a page token; refusing to loop.");
            }

            pageToken = next;
        }

        throw new InvalidOperationException($"The Cloud Logging read was still paginating after {MaxPages} pages; refusing to return a partial window.");
    }

    /// <summary>
    /// Reads one log entry into an <see cref="AuditTurnEntry"/>, or returns null when it has no usable trace ID or time. Only the
    /// allowlisted fields are touched; the response text is not.
    /// </summary>
    public static AuditTurnEntry? TryMap(JsonElement entry, string configuredApp, bool capturePrompt)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var traceId = NormalizeTrace(Str(entry, "trace"));
        if (!GeminiIdentifiers.IsSafe(traceId)   // the id becomes a key, a link and a 128-character column
            || !DateTimeOffset.TryParse(
                Str(entry, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when)
            || !entry.TryGetProperty("jsonPayload", out var payload)
            || payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var requestName = Str(payload, "request", "name");
        var app = requestName is not null && EngineInName().Match(requestName) is { Success: true } engine
            ? engine.Groups["e"].Value
            : configuredApp;

        var sessionName = Str(payload, "response", "answer", "name");
        var session = sessionName is not null && SessionInName().Match(sessionName) is { Success: true } s ? s.Groups["s"].Value : null;

        string? prompt = null;
        var elided = false;
        if (capturePrompt)
        {
            (prompt, elided) = ReadPrompt(payload);
        }

        return new AuditTurnEntry
        {
            Timestamp = when.UtcDateTime,
            InsertId = NullIfBlank(Str(entry, "insertId")),
            TraceId = traceId!,   // checked non-null by IsSafe above
            AppId = app,
            UserPrincipal = NullIfBlank(Str(payload, "userIamPrincipal")),
            SelectionMode = ParseMode(Str(payload, "response", "modelInfo", "modelSelectionMode")),
            Model = NullIfBlank(Str(payload, "response", "modelInfo", "model")),
            RequestedModel = NullIfBlank(Str(payload, "response", "modelInfo", "requestedModel")),
            AnswerState = NullIfBlank(Str(payload, "response", "answer", "state")),
            SessionId = session,
            ReplyCharCount = ReplyLength(payload),
            PromptText = prompt,
            ContentElided = elided,
        };
    }

    // Only the length of the reply is kept; the string is not stored, logged or returned. A reply that is absent or not text has no length.
    private static int? ReplyLength(JsonElement payload) =>
        payload.TryGetProperty("serviceTextReply", out var reply) && reply.ValueKind == JsonValueKind.String
            ? reply.GetString()?.Length
            : null;

    /// <summary>The log's trace field is a bare ID in the spike's entries, though Cloud Logging normally writes <c>projects/p/traces/id</c>; both are accepted.</summary>
    public static string? NormalizeTrace(string? trace)
    {
        if (string.IsNullOrWhiteSpace(trace))
        {
            return null;
        }

        var id = trace.Trim();
        var slash = id.LastIndexOf('/');
        id = slash >= 0 ? id[(slash + 1)..] : id;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    internal static string BuildFilter(string project, string app, DateTime from, DateTime to) =>
        $"logName=\"projects/{project}/logs/{LogId}\" "
        + "AND jsonPayload.logMetadata.methodName=\"StreamAssist\" "
        + $"AND jsonPayload.request.name:\"/engines/{app}/\" "
        + $"AND timestamp>=\"{Timestamp(from)}\" AND timestamp<\"{Timestamp(to)}\"";

    private static string Timestamp(DateTime utc) =>
        utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    private static TurnSelectionMode ParseMode(string? value)
    {
        var mode = (value ?? string.Empty).Trim();
        if (mode.StartsWith("MODEL_SELECTION_MODE_", StringComparison.OrdinalIgnoreCase))
        {
            mode = mode["MODEL_SELECTION_MODE_".Length..];
        }

        return mode.ToUpperInvariant() switch
        {
            "AUTO" => TurnSelectionMode.Auto,
            "EXPLICIT" => TurnSelectionMode.Explicit,
            _ => TurnSelectionMode.Unknown,
        };
    }

    // The prompt is the joined text parts, falling back to a plain text field, and the query can also be a bare string. A text
    // that is exactly the placeholder means content logging is off: that part is dropped, and if nothing else is left the entry
    // is flagged as elided. A query with no text at all is simply no prompt (null, not elided).
    private static (string? Text, bool Elided) ReadPrompt(JsonElement payload)
    {
        if (!payload.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.Object
            || !request.TryGetProperty("query", out var query))
        {
            return (null, false);
        }

        var texts = new List<string>();
        if (query.ValueKind == JsonValueKind.String)
        {
            if (query.GetString() is { } bare)
            {
                texts.Add(bare);
            }
        }
        else if (query.ValueKind == JsonValueKind.Object)
        {
            if (query.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object && Str(part, "text") is { } text)
                    {
                        texts.Add(text);
                    }
                }
            }

            if (texts.Count == 0 && Str(query, "text") is { } plain)
            {
                texts.Add(plain);
            }
        }

        var real = texts.Where(t => !string.IsNullOrWhiteSpace(t) && !IsElided(t)).ToList();
        if (real.Count > 0)
        {
            return (string.Join('\n', real), false);
        }

        return (null, texts.Any(IsElided));
    }

    private static bool IsElided(string text) => string.Equals(text.Trim(), ElidedMarker, StringComparison.Ordinal);

    // Follows a path of object properties and returns the string at the end, or null if any step is missing or not a string.
    private static string? Str(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current))
            {
                return null;
            }
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void ThrowIfNotSuccess(HttpResponseMessage response, int quotaRetries)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException(
                $"The Cloud Logging read was still over its request quota (429) after waiting and trying again {quotaRetries} times. "
                + "Nothing was stored. Try again in a few minutes, or read a shorter window.");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                $"The Cloud Logging read returned {(int)response.StatusCode}. The service account needs to be able to read the "
                + "project's logs (Logs Viewer, roles/logging.viewer, per Google's usage-audit page; unverified for this log), "
                + "the Cloud Logging API must be enabled there, and the access token must not have expired during a long read.");
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            throw new InvalidOperationException(
                $"The Cloud Logging read returned {(int)response.StatusCode}. Check DiscoveryEngineProjectId and AppId in the credential.");
        }

        response.EnsureSuccessStatusCode();
    }

    [GeneratedRegex("/engines/(?<e>[^/]+)")]
    private static partial Regex EngineInName();

    [GeneratedRegex("/sessions/(?<s>[^/]+)")]
    private static partial Regex SessionInName();
}

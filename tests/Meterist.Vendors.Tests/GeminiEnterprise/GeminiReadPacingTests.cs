using Meterist.Core.Models;
using Meterist.Vendors.GeminiEnterprise;
using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

/// <summary>
/// The page pacing and 429 handling of the Cloud Logging and Cloud Trace reads. The first live pull of a 30-day window read 64 log
/// pages in a row and was refused with 429 on the next (the log's per-minute read quota), so a read now spaces its requests and
/// waits out a 429 instead of giving up. The waits are recorded, never slept, so these tests are instant.
/// </summary>
public class GeminiReadPacingTests
{
    private static readonly DateTime From = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);

    private static readonly GeminiCredential Credential = new()
    {
        ServiceAccountJson = "{}",
        BillingProjectId = "billing",
        BillingDatasetId = "d",
        BillingTableId = "t",
        DiscoveryEngineProjectId = "proj-1",
        AppId = "app-1",
    };

    private const string LogPath = "/v2/entries:list";
    private const string TracePath = "/v1/projects/proj-1/traces";

    private static string Entry(string trace) =>
        $$"""
        { "insertId": "ins-{{trace}}", "timestamp": "2026-12-01T10:00:00.123456789Z", "trace": "{{trace}}",
          "jsonPayload": {
            "logMetadata": { "methodName": "StreamAssist" },
            "userIamPrincipal": "ann@example.test",
            "request": { "name": "projects/1/locations/global/collections/default_collection/engines/app-1/assistants/default_assistant" },
            "response": { "modelInfo": { "modelSelectionMode": "MODEL_SELECTION_MODE_AUTO", "model": "model-a" },
                          "answer": { "state": "SUCCEEDED", "name": "projects/1/locations/global/collections/default_collection/engines/app-1/sessions/s/answers/a" } }
          } }
        """;

    private static string LogPage(string trace, string? next = null) =>
        $$"""{ "entries": [ {{Entry(trace)}} ]{{(next is null ? "" : $", \"nextPageToken\": \"{next}\"")}} }""";

    private static string TracePage(string id) =>
        $$"""
        { "traces": [ { "projectId": "proj-1", "traceId": "{{id}}", "spans": [
          { "spanId": "1", "name": "AssistantService/StreamAssist", "startTime": "2026-12-01T10:00:00.000000Z", "endTime": "2026-12-01T10:00:02.000000Z", "labels": {} },
          { "spanId": "2", "name": "generate_content model-a", "startTime": "2026-12-01T10:00:01.000000Z", "endTime": "2026-12-01T10:00:02.000000Z",
            "labels": { "gen_ai.request.model": "model-a", "gen_ai.usage.input_tokens": "10", "gen_ai.usage.output_tokens": "5",
                        "cloud.resource.id": "//discoveryengine.googleapis.com/projects/1/locations/global/collections/default_collection/engines/app-1/agents/default" } }
        ] } ] }
        """;

    private static IResponseBuilder Ok(string body) =>
        Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body);

    private static IResponseBuilder TooMany(string? retryAfter = null)
    {
        var response = Response.Create().WithStatusCode(429).WithBody("{}");
        return retryAfter is null ? response : response.WithHeader("Retry-After", retryAfter);
    }

    private static (GeminiReadPacing Pacing, List<TimeSpan> Delays) Pacing(TimeSpan? minInterval = null)
    {
        var delays = new List<TimeSpan>();
        return (new GeminiReadPacing
        {
            MinInterval = minInterval ?? TimeSpan.Zero,
            Delay = (time, _) =>
            {
                delays.Add(time);
                return Task.CompletedTask;
            },
        }, delays);
    }

    private static HttpGeminiAuditLogRepository AuditLog(WireMockServer server, GeminiReadPacing pacing, ILogger<HttpGeminiAuditLogRepository>? logger = null) =>
        new(new HttpClient { BaseAddress = new Uri(server.Url + "/") }, new FakeToken(), logger ?? new ListLogger<HttpGeminiAuditLogRepository>(), pacing);

    private static HttpGeminiTraceRepository Traces(WireMockServer server, GeminiReadPacing pacing) =>
        new(new HttpClient { BaseAddress = new Uri(server.Url + "/") }, new FakeToken(), new ListLogger<HttpGeminiTraceRepository>(), pacing);

    // Serves a 429 for each entry of "tooMany" in order and then 200 with the body; the scenario state counts the requests.
    private static void Sequence(WireMockServer server, string path, IReadOnlyList<IResponseBuilder> responses, bool post)
    {
        for (var i = 0; i < responses.Count; i++)
        {
            var request = post ? Request.Create().WithPath(path).UsingPost() : Request.Create().WithPath(path).UsingGet();
            var mapping = server.Given(request).InScenario("sequence");
            if (i > 0)
            {
                mapping = mapping.WhenStateIs($"step-{i}");
            }

            mapping.WillSetStateTo($"step-{i + 1}").RespondWith(responses[i]);
        }
    }

    [Fact]
    public async Task AuditLog_SpacesItsPageRequests()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath(LogPath).UsingPost().WithBody(b => b != null && !b.Contains("pageToken"))).RespondWith(Ok(LogPage("t-1", "TOKEN-2")));
        server.Given(Request.Create().WithPath(LogPath).UsingPost().WithBody(b => b != null && b.Contains("\"TOKEN-2\""))).RespondWith(Ok(LogPage("t-2", "TOKEN-3")));
        server.Given(Request.Create().WithPath(LogPath).UsingPost().WithBody(b => b != null && b.Contains("\"TOKEN-3\""))).RespondWith(Ok(LogPage("t-3")));
        var (pacing, delays) = Pacing(TimeSpan.FromSeconds(1));

        var result = await AuditLog(server, pacing).ListTurnEntriesAsync(Credential, From, To, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Entries.Count);
        Assert.Equal(2, delays.Count);                                   // between page 1 and 2, and 2 and 3; none before the first
        Assert.All(delays, d => Assert.InRange(d, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task AuditLog_A429_IsWaitedOutForTheTimeTheResponseNames_ThenTheSamePageIsTriedAgain()
    {
        using var server = WireMockServer.Start();
        Sequence(server, LogPath, [TooMany("7"), Ok(LogPage("t-1"))], post: true);
        var (pacing, delays) = Pacing();
        var logger = new ListLogger<HttpGeminiAuditLogRepository>();

        var result = await AuditLog(server, pacing, logger).ListTurnEntriesAsync(Credential, From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["t-1"], result.Entries.Select(e => e.TraceId));
        Assert.Equal([TimeSpan.FromSeconds(7)], delays);
        Assert.Equal(2, server.LogEntries.Count());
        var line = Assert.Single(logger.Lines, l => l.Contains("quota"));
        Assert.Contains("page 1", line);
        Assert.Contains("7 s", line);
    }

    [Fact]
    public async Task AuditLog_A429WithNoTime_WaitsTheDefault_AndATimeOverTheCapIsCapped()
    {
        using var server = WireMockServer.Start();
        Sequence(server, LogPath, [TooMany(), TooMany("86400"), Ok(LogPage("t-1"))], post: true);
        var (pacing, delays) = Pacing();

        await AuditLog(server, pacing).ListTurnEntriesAsync(Credential, From, To, TestContext.Current.CancellationToken);

        Assert.Equal([pacing.DefaultRetryDelay, pacing.MaxRetryDelay], delays);
    }

    [Fact]
    public async Task AuditLog_ARetryAfterGivenAsADate_IsWaitedOutToo()
    {
        using var server = WireMockServer.Start();
        var date = DateTime.UtcNow.AddSeconds(30).ToString("R");
        Sequence(server, LogPath, [TooMany(date), Ok(LogPage("t-1"))], post: true);
        var (pacing, delays) = Pacing();

        await AuditLog(server, pacing).ListTurnEntriesAsync(Credential, From, To, TestContext.Current.CancellationToken);

        Assert.InRange(Assert.Single(delays), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(31));
    }

    [Fact]
    public async Task AuditLog_AQuotaThatNeverClears_FailsClearly_AfterTheRetries_WithNothingInTheMessage()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath(LogPath).UsingPost()).RespondWith(TooMany());
        var (pacing, delays) = Pacing();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AuditLog(server, pacing).ListTurnEntriesAsync(Credential, From, To, TestContext.Current.CancellationToken));

        Assert.Equal(pacing.MaxQuotaRetries + 1, server.LogEntries.Count());
        Assert.Equal(pacing.MaxQuotaRetries, delays.Count);
        Assert.Contains("429", error.Message);
        Assert.Contains("Nothing was stored", error.Message);
        Assert.DoesNotContain("proj-1", error.Message);
        Assert.DoesNotContain("app-1", error.Message);
    }

    [Fact]
    public async Task AuditLog_ARetriedPage_AsksForTheSamePageAsBefore()
    {
        using var server = WireMockServer.Start();
        Sequence(server, LogPath, [Ok(LogPage("t-1", "TOKEN-2")), TooMany("1"), Ok(LogPage("t-2"))], post: true);
        var (pacing, _) = Pacing();

        var result = await AuditLog(server, pacing).ListTurnEntriesAsync(Credential, From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["t-1", "t-2"], result.Entries.Select(e => e.TraceId));
        var bodies = server.LogEntries.Select(e => e.RequestMessage!.Body!).ToList();
        Assert.Equal(3, bodies.Count);
        Assert.Equal(bodies[1], bodies[2]);                              // the retry repeats page 2 exactly, token included
        Assert.Contains("TOKEN-2", bodies[1]);
    }

    [Fact]
    public async Task Traces_A429_IsWaitedOut_ThenTheSamePageIsTriedAgain()
    {
        using var server = WireMockServer.Start();
        Sequence(server, TracePath, [TooMany("3"), Ok(TracePage("trace-1"))], post: false);
        var (pacing, delays) = Pacing();

        var result = await Traces(server, pacing).ListTurnTracesAsync(Credential, From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-1"], result.Traces.Select(t => t.TraceId));
        Assert.Equal([TimeSpan.FromSeconds(3)], delays);
    }

    [Fact]
    public async Task Traces_AQuotaThatNeverClears_FailsClearly()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath(TracePath).UsingGet()).RespondWith(TooMany());
        var (pacing, _) = Pacing();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Traces(server, pacing).ListTurnTracesAsync(Credential, From, To, TestContext.Current.CancellationToken));

        Assert.Contains("Cloud Trace", error.Message);
        Assert.Contains("429", error.Message);
    }

    [Fact]
    public void TheDefaults_StayUnderCloudLoggingsDefaultReadQuota()
    {
        // 60 reads a minute is one a second; a margin keeps a pull from using the whole quota of a project others read too.
        Assert.True(GeminiReadPacing.ForAuditLog.MinInterval >= TimeSpan.FromSeconds(1.2));
        Assert.True(GeminiReadPacing.ForAuditLog.DefaultRetryDelay > TimeSpan.FromSeconds(60));

        // Half a second between trace pages was refused with 429 every 20 to 30 pages on the first live 30-day pull.
        Assert.True(GeminiReadPacing.ForTraces.MinInterval >= TimeSpan.FromSeconds(2));
    }

    private sealed class FakeToken : IGeminiAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(GeminiCredential credential, CancellationToken cancellationToken = default) =>
            Task.FromResult("fake-token");
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines => _lines;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Add(formatter(state, exception));
    }
}

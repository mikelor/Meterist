using System.Reflection;
using System.Text.Json;
using Meterist.Core.Models;
using Meterist.Vendors.GeminiEnterprise;
using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

/// <summary>
/// The Cloud Logging read of the Gemini Enterprise user-activity log. Bodies follow the field paths the owner's manual spike
/// checked against real entries, with invented people, prompts and IDs; every prompt and response here is synthetic. Not yet read
/// from a live project.
/// </summary>
public class GeminiAuditLogTests
{
    private const string PromptSentinel = "SENTINEL-PROMPT-DO-NOT-LEAK";
    private const string ResponseSentinel = "SENTINEL-RESPONSE-DO-NOT-LEAK";

    private static readonly DateTime From = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);

    private static GeminiCredential Credential(bool capture = false, string? app = "app-1", string? project = "proj-1") => new()
    {
        ServiceAccountJson = "{}",
        BillingProjectId = "billing",
        BillingDatasetId = "d",
        BillingTableId = "t",
        DiscoveryEngineProjectId = project,
        AppId = app,
        PromptCapture = capture,
    };

    private static string Entry(
        string trace = "trace-1",
        string time = "2026-12-01T10:00:00.123456789Z",
        string user = "ann@example.test",
        string mode = "MODEL_SELECTION_MODE_AUTO",
        string model = "model-a",
        string? requested = null,
        string prompt = PromptSentinel,
        string answerName = "projects/1/locations/global/collections/default_collection/engines/app-1/sessions/sess-9/answers/a1") =>
        $$"""
        { "insertId": "ins-{{trace}}", "timestamp": "{{time}}", "trace": "{{trace}}",
          "jsonPayload": {
            "logMetadata": { "methodName": "StreamAssist" },
            "userIamPrincipal": "{{user}}",
            "request": { "name": "projects/1/locations/global/collections/default_collection/engines/app-1/assistants/default_assistant",
                         "query": { "parts": [ { "text": "{{prompt}}" } ] } },
            "response": { "modelInfo": { "modelSelectionMode": "{{mode}}", "model": "{{model}}"{{(requested is null ? "" : $", \"requestedModel\": \"{requested}\"")}} },
                          "answer": { "state": "SUCCEEDED", "name": "{{answerName}}" } },
            "serviceTextReply": "{{ResponseSentinel}}"
          } }
        """;

    private static string Page(string entries, string? next = null) =>
        $$"""{ "entries": [ {{entries}} ]{{(next is null ? "" : $", \"nextPageToken\": \"{next}\"")}} }""";

    private static HttpGeminiAuditLogRepository Repository(WireMockServer server, ILogger<HttpGeminiAuditLogRepository>? logger = null) =>
        new(new HttpClient { BaseAddress = new Uri(server.Url + "/") }, new FakeToken(), logger ?? new ListLogger(), GeminiReadPacing.None);

    private static void Respond(WireMockServer server, string body) =>
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost()).RespondWith(Json(body));

    private static IResponseBuilder Json(string body) =>
        Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body);

    [Fact]
    public async Task Read_PostsTheFilterForTheAppAndWindow_WithTheBearerToken()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry()));

        await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        var request = Assert.Single(server.LogEntries).RequestMessage;
        Assert.Equal("POST", request!.Method);
        Assert.Equal("Bearer fake-token", request.Headers!["Authorization"].Single());
        using var body = JsonDocument.Parse(request.Body!);
        var root = body.RootElement;
        Assert.Equal("projects/proj-1", root.GetProperty("resourceNames")[0].GetString());
        Assert.Equal("timestamp asc", root.GetProperty("orderBy").GetString());
        Assert.Equal(100, root.GetProperty("pageSize").GetInt32());
        var filter = root.GetProperty("filter").GetString()!;
        Assert.Contains("logName=\"projects/proj-1/logs/discoveryengine.googleapis.com%2Fgemini_enterprise_user_activity\"", filter);
        Assert.Contains("jsonPayload.logMetadata.methodName=\"StreamAssist\"", filter);
        Assert.Contains("jsonPayload.request.name:\"/engines/app-1/\"", filter);
        Assert.Contains("timestamp>=\"2026-12-01T00:00:00.0000000Z\"", filter);
        Assert.Contains("timestamp<\"2026-12-02T00:00:00.0000000Z\"", filter);
    }

    [Fact]
    public async Task Read_MapsAnAutoTurnAndAnExplicitTurn()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(
            Entry("trace-1") + "," + Entry("projects/proj-1/traces/trace-2", user: "bob@example.test", mode: "MODEL_SELECTION_MODE_EXPLICIT", model: "model-b", requested: "model-b")));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.SkippedEntries);
        var auto = result.Entries[0];
        Assert.Equal("trace-1", auto.TraceId);
        Assert.Equal("ins-trace-1", auto.InsertId);
        // Cloud Logging writes nanoseconds; the parse keeps what a DateTime can hold (a tick is 100 ns).
        Assert.True((auto.Timestamp - new DateTime(2026, 12, 1, 10, 0, 0, 123, DateTimeKind.Utc).AddTicks(4567)).Duration() < TimeSpan.FromTicks(2));
        Assert.Equal(DateTimeKind.Utc, auto.Timestamp.Kind);
        Assert.Equal("app-1", auto.AppId);
        Assert.Equal("ann@example.test", auto.UserPrincipal);
        Assert.Equal(TurnSelectionMode.Auto, auto.SelectionMode);
        Assert.Equal("model-a", auto.Model);
        Assert.Null(auto.RequestedModel);
        Assert.Equal("SUCCEEDED", auto.AnswerState);
        Assert.Equal("sess-9", auto.SessionId);

        var explicitTurn = result.Entries[1];
        Assert.Equal("trace-2", explicitTurn.TraceId);   // a "projects/.../traces/" prefix is dropped
        Assert.Equal(TurnSelectionMode.Explicit, explicitTurn.SelectionMode);
        Assert.Equal("model-b", explicitTurn.RequestedModel);
    }

    [Fact]
    public async Task Read_WithCaptureOff_NeverTakesThePromptAndDoesNotLookAtIt()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry() + "," + Entry("trace-2", prompt: "<elided>")));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(capture: false), From, To, TestContext.Current.CancellationToken);

        Assert.All(result.Entries, e =>
        {
            Assert.Null(e.PromptText);
            Assert.False(e.ContentElided);
        });
    }

    [Fact]
    public async Task Read_WithCaptureOn_TakesThePromptText_AndFlagsAnElidedOne()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry() + "," + Entry("trace-2", prompt: "<elided>")));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(capture: true), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(PromptSentinel, result.Entries[0].PromptText);
        Assert.False(result.Entries[0].ContentElided);
        Assert.Null(result.Entries[1].PromptText);
        Assert.True(result.Entries[1].ContentElided);
    }

    [Fact]
    public void TryMap_JoinsTextParts_AcceptsAPlainQueryString_AndOnlyTheExactPlaceholderMeansElided()
    {
        static AuditTurnEntry? Map(string query) => HttpGeminiAuditLogRepository.TryMap(
            JsonDocument.Parse($$"""
                { "timestamp": "2026-12-01T10:00:00Z", "trace": "t1",
                  "jsonPayload": { "request": { "query": {{query}} } } }
                """).RootElement,
            "app-1",
            capturePrompt: true);

        Assert.Equal("one\ntwo", Map("""{ "parts": [ { "text": "one" }, { "inlineData": {} }, { "text": "two" } ] }""")!.PromptText);
        Assert.Equal("plain", Map("""{ "text": "plain" }""")!.PromptText);
        Assert.Equal("bare", Map("\"bare\"")!.PromptText);

        // The placeholder, exactly, means content logging is off.
        var elided = Map("""{ "parts": [ { "text": "<elided>" } ] }""")!;
        Assert.Null(elided.PromptText);
        Assert.True(elided.ContentElided);
        Assert.True(Map("\"  <elided>  \"")!.ContentElided);

        // A prompt that merely mentions it, or has one elided part among real ones, is a prompt.
        var mention = Map("""{ "parts": [ { "text": "what does <elided> mean?" } ] }""")!;
        Assert.Equal("what does <elided> mean?", mention.PromptText);
        Assert.False(mention.ContentElided);
        var mixed = Map("""{ "parts": [ { "text": "<elided>" }, { "text": "real" } ] }""")!;
        Assert.Equal("real", mixed.PromptText);
        Assert.False(mixed.ContentElided);

        // No text at all is no prompt, which is not the same as elided.
        var none = Map("""{ "parts": [ { "inlineData": {} } ] }""")!;
        Assert.Null(none.PromptText);
        Assert.False(none.ContentElided);
        Assert.False(Map("null")!.ContentElided);
        Assert.Null(Map("null")!.PromptText);
    }

    [Fact]
    public async Task Read_NeverReadsTheResponseText_ItIsNotInAnyFieldOfAnyEntry()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry()));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(capture: true), From, To, TestContext.Current.CancellationToken);

        foreach (var property in typeof(AuditTurnEntry).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.DoesNotContain("Response", property.Name, StringComparison.OrdinalIgnoreCase);
            if (property.GetValue(result.Entries[0]) is string value)
            {
                Assert.DoesNotContain(ResponseSentinel, value, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task Read_KeepsOnlyTheLengthOfTheReply_NeverTheText()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry("trace-1")));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(capture: true), From, To, TestContext.Current.CancellationToken);

        var entry = Assert.Single(result.Entries);
        Assert.Equal(ResponseSentinel.Length, entry.ReplyCharCount);   // the synthetic reply's length, and nothing else about it
        foreach (var property in typeof(AuditTurnEntry).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetValue(entry) is string value)
            {
                Assert.DoesNotContain(ResponseSentinel, value, StringComparison.Ordinal);
            }
        }

        Assert.DoesNotContain(typeof(AuditTurnEntry).GetProperties(), p => p.PropertyType == typeof(string) && p.Name.Contains("Reply", StringComparison.OrdinalIgnoreCase));   // no string property could hold it
    }

    [Theory]
    [InlineData("\"unrelated\": \"x\"")]                   // no reply at all
    [InlineData("\"serviceTextReply\": 42")]               // not text
    [InlineData("\"serviceTextReply\": null")]
    [InlineData("\"serviceTextReply\": { \"text\": \"x\" }")]
    public async Task Read_AReplyThatIsAbsentOrNotText_HasNoLength(string replacement)
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry("trace-1").Replace($"\"serviceTextReply\": \"{ResponseSentinel}\"", replacement, StringComparison.Ordinal)));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(result.Entries).ReplyCharCount);
    }

    [Fact]
    public async Task Read_AnEmptyReply_HasLengthZero_NotNull()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry("trace-1").Replace($"\"serviceTextReply\": \"{ResponseSentinel}\"", "\"serviceTextReply\": \"\"", StringComparison.Ordinal)));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(0, Assert.Single(result.Entries).ReplyCharCount);
    }

    [Fact]
    public async Task Read_SkipsAnEntryWhoseTraceIdIsNotAPlainId()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry("trace-ok") + "," + Entry("has space") + "," + Entry(new string('a', 129))));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-ok"], result.Entries.Select(e => e.TraceId));
        Assert.Equal(2, result.SkippedEntries);
    }

    [Fact]
    public async Task Read_SkipsAndCountsEntriesWithNoTraceOrNoReadableTime()
    {
        using var server = WireMockServer.Start();
        var noTrace = Entry().Replace("\"trace\": \"trace-1\"", "\"trace\": \"\"");
        var badTime = Entry("trace-3", time: "not a time");
        Respond(server, Page(Entry("trace-2") + "," + noTrace + "," + badTime + ", 42, { \"insertId\": \"x\" }"));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-2"], result.Entries.Select(e => e.TraceId));
        Assert.Equal(4, result.SkippedEntries);
    }

    [Fact]
    public async Task Read_FollowsThePageToken_AndSendsItBack()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost().WithBody(b => b != null && !b.Contains("pageToken")))
            .RespondWith(Json(Page(Entry("trace-1"), "PAGE_TOKEN_2")));
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost().WithBody(b => b != null && b.Contains("\"pageToken\":\"PAGE_TOKEN_2\"")))
            .RespondWith(Json(Page(Entry("trace-2"))));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-1", "trace-2"], result.Entries.Select(e => e.TraceId));
        var requests = server.LogEntries.Select(e => JsonDocument.Parse(e.RequestMessage!.Body!).RootElement).ToList();
        Assert.Equal(2, requests.Count);
        foreach (var name in new[] { "filter", "orderBy", "resourceNames", "pageSize" })
        {
            Assert.Equal(requests[0].GetProperty(name).ToString(), requests[1].GetProperty(name).ToString());   // the same query is repeated with the token
        }
    }

    [Fact]
    public async Task Read_AnEmptyPageThatCarriesAToken_KeepsGoing()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost().WithBody(b => b != null && !b.Contains("pageToken")))
            .RespondWith(Json("""{ "nextPageToken": "PAGE_TOKEN_2" }"""));
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost().WithBody(b => b != null && b.Contains("pageToken")))
            .RespondWith(Json(Page(Entry("trace-2"))));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-2"], result.Entries.Select(e => e.TraceId));
    }

    [Fact]
    public async Task Read_AJsonPayloadThatIsNotAnObject_OrATraceThatIsNotAString_IsSkippedNotFatal()
    {
        using var server = WireMockServer.Start();
        var stringPayload = """{ "timestamp": "2026-12-01T10:00:00Z", "trace": "t-a", "jsonPayload": "text" }""";
        var numberTrace = """{ "timestamp": "2026-12-01T10:00:00Z", "trace": 5, "jsonPayload": {} }""";
        Respond(server, Page(Entry("trace-ok") + "," + stringPayload + "," + numberTrace));

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-ok"], result.Entries.Select(e => e.TraceId));
        Assert.Equal(2, result.SkippedEntries);
    }

    [Fact]
    public async Task Read_ATooManyRequestsAnswer_ThrowsRatherThanReturningAPartialWindow()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost()).RespondWith(Response.Create().WithStatusCode(429));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("429", error.Message);
    }

    [Fact]
    public async Task Read_AWindowInLocalOrUnspecifiedKind_IsSentAsUtc()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry()));
        var unspecified = DateTime.SpecifyKind(From, DateTimeKind.Unspecified);
        var local = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(To, TimeZoneInfo.Local), DateTimeKind.Local);

        await Repository(server).ListTurnEntriesAsync(Credential(), unspecified, local, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(Assert.Single(server.LogEntries).RequestMessage!.Body!);
        var filter = body.RootElement.GetProperty("filter").GetString()!;
        Assert.Contains("timestamp>=\"2026-12-01T00:00:00.0000000Z\"", filter);
        Assert.Contains("timestamp<\"2026-12-02T00:00:00.0000000Z\"", filter);
    }

    [Fact]
    public async Task Read_ACancelledToken_StopsTheRead()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry()));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(), From, To, cts.Token));
    }

    [Fact]
    public async Task Read_ABodyThatFailsToParse_NeverEchoesAPromptFromIt()
    {
        using var server = WireMockServer.Start();
        Respond(server, "{ \"entries\": [ { \"jsonPayload\": { \"request\": { \"query\": \"" + PromptSentinel + "\" ");   // truncated JSON

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(capture: true), From, To, TestContext.Current.CancellationToken));

        Assert.DoesNotContain(PromptSentinel, error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task Read_ARepeatedPageToken_IsRefused_NotLoopedOn()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry(), "SAME_TOKEN"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("repeated a page token", error.Message);
        Assert.DoesNotContain("SAME_TOKEN", error.Message);
    }

    [Fact]
    public async Task Read_ABlankPageToken_IsRefused()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Entry(), "   "));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Read_NoEntriesKey_IsAnEmptyWindow_NotAnError()
    {
        using var server = WireMockServer.Start();
        Respond(server, "{}");

        var result = await Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Empty(result.Entries);
        Assert.Equal(0, result.SkippedEntries);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("")]
    public async Task Read_ABodyThatIsNotAnEntryList_IsRefused_WithoutEchoingIt(string body)
    {
        using var server = WireMockServer.Start();
        Respond(server, body);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("refusing to return a partial window", error.Message);
        if (body.Length > 0)
        {
            Assert.DoesNotContain(body, error.Message);
        }
    }

    [Theory]
    [InlineData(401, "Logs Viewer")]
    [InlineData(403, "Logs Viewer")]
    [InlineData(404, "DiscoveryEngineProjectId")]
    [InlineData(400, "AppId")]
    public async Task Read_AnErrorStatus_SaysWhatToCheck(int status, string expected)
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost()).RespondWith(Response.Create().WithStatusCode(status).WithBody("SENTINEL-ERROR-BODY"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("SENTINEL-ERROR-BODY", error.Message);
    }

    [Fact]
    public async Task Read_AServerError_ThrowsRatherThanReturningAPartialWindow()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost()).RespondWith(Response.Create().WithStatusCode(500));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(), From, To, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(null, "proj-1")]
    [InlineData("app-1", null)]
    [InlineData("", "proj-1")]
    public async Task Read_WithoutTheTurnSettings_SaysItIsNotSetUp_AndSendsNothing(string? app, string? project)
    {
        using var server = WireMockServer.Start();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(app: app, project: project), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("not set up", error.Message);
        Assert.Empty(server.LogEntries);
    }

    [Theory]
    [InlineData("app\"x")]
    [InlineData("a/b")]
    [InlineData("app\n")]
    [InlineData("a b\" OR \"1\"=\"1")]
    public async Task Read_AnAppIdThatCouldChangeTheFilter_IsRefusedBeforeAnyRequest(string app)
    {
        using var server = WireMockServer.Start();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(app: app), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("AppId", error.Message);
        Assert.Empty(server.LogEntries);
    }

    [Fact]
    public async Task Read_ABadProjectId_IsRefusedBeforeAnyRequest()
    {
        using var server = WireMockServer.Start();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnEntriesAsync(Credential(project: "p\"q"), From, To, TestContext.Current.CancellationToken));

        Assert.Empty(server.LogEntries);
    }

    [Fact]
    public async Task Read_AnEmptyBackwardsOrOverLongWindow_IsRefused()
    {
        using var server = WireMockServer.Start();
        var repository = Repository(server);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(() => repository.ListTurnEntriesAsync(Credential(), From, From, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.ListTurnEntriesAsync(Credential(), To, From, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.ListTurnEntriesAsync(Credential(), From, From.AddDays(31), ct));
        Assert.Empty(server.LogEntries);

        Respond(server, Page(Entry()));
        await repository.ListTurnEntriesAsync(Credential(), From, From.AddDays(30), ct);   // exactly the retention is allowed
    }

    [Fact]
    public async Task Read_WritesNoPromptResponseUserOrTokenToAnyLogLine()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost().WithBody(b => b != null && !b.Contains("pageToken")))
            .RespondWith(Json(Page(Entry("trace-1"), "SECRET_PAGE_TOKEN")));
        server.Given(Request.Create().WithPath("/v2/entries:list").UsingPost().WithBody(b => b != null && b.Contains("pageToken")))
            .RespondWith(Json(Page(Entry("trace-2"))));
        var logger = new ListLogger();

        await Repository(server, logger).ListTurnEntriesAsync(Credential(capture: true), From, To, TestContext.Current.CancellationToken);

        Assert.NotEmpty(logger.Lines);   // it does log counts and page numbers, so the check is not vacuous
        foreach (var line in logger.Lines)
        {
            Assert.DoesNotContain(PromptSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain(ResponseSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain("ann@example.test", line, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET_PAGE_TOKEN", line, StringComparison.Ordinal);
            Assert.DoesNotContain("fake-token", line, StringComparison.Ordinal);
            Assert.DoesNotContain("app-1", line, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("trace-1", "trace-1")]
    [InlineData("projects/p/traces/abc123", "abc123")]
    [InlineData("  spaced  ", "spaced")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    [InlineData("projects/p/traces/", null)]
    public void NormalizeTrace_AcceptsABareIdOrAResourceName(string? input, string? expected) =>
        Assert.Equal(expected, HttpGeminiAuditLogRepository.NormalizeTrace(input));

    private sealed class FakeToken : IGeminiAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(GeminiCredential credential, CancellationToken cancellationToken = default) =>
            Task.FromResult("fake-token");
    }

    private sealed class ListLogger : ILogger<HttpGeminiAuditLogRepository>
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines => _lines;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Add(formatter(state, exception));
    }
}

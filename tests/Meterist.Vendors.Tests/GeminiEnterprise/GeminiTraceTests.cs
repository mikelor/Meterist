using System.Text.Json;
using Meterist.Core.Models;
using Meterist.Vendors.GeminiEnterprise;
using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

/// <summary>
/// The Cloud Trace read of the model calls behind Gemini Enterprise turns. Bodies follow the span names and labels the owner's
/// manual spike saw, with invented IDs; labels that could carry content hold sentinels so the tests can prove they are never
/// copied. Not yet read from a live project.
/// </summary>
public class GeminiTraceTests
{
    private const string ContentSentinel = "SENTINEL-LABEL-CONTENT-DO-NOT-LEAK";

    private static readonly DateTime From = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);

    private static GeminiCredential Credential(string? app = "app-1", string? project = "proj-1") => new()
    {
        ServiceAccountJson = "{}",
        BillingProjectId = "billing",
        BillingDatasetId = "d",
        BillingTableId = "t",
        DiscoveryEngineProjectId = project,
        AppId = app,
    };

    private static string Resource(string engine) =>
        $"//discoveryengine.googleapis.com/projects/1/locations/global/collections/default_collection/engines/{engine}/agents/default";

    private static string Span(string name, string start, string end, string labels = "") =>
        $$"""{ "spanId": "1", "name": "{{name}}", "startTime": "{{start}}", "endTime": "{{end}}", "labels": { {{labels}} } }""";

    private static string GenerateSpan(string model, string start, string end, string input, string output, string engine = "app-1") =>
        Span(
            "generate_content " + model, start, end,
            $"\"gen_ai.request.model\": \"{model}\", \"gen_ai.usage.input_tokens\": \"{input}\", \"gen_ai.usage.output_tokens\": \"{output}\", "
            + $"\"gemini_enterprise.assist_token\": \"tok\", \"cloud.resource.id\": \"{Resource(engine)}\", \"gen_ai.prompt\": \"{ContentSentinel}\"");

    private static string Trace(string id, params string[] spans) =>
        $$"""{ "projectId": "proj-1", "traceId": "{{id}}", "spans": [ {{string.Join(",", spans)}} ] }""";

    // A turn as the spike saw it: the root, the agent invocation, a tool, a search, and two model calls.
    private static string Turn(string id = "trace-1", string engine = "app-1") => Trace(
        id,
        Span("AssistantService/StreamAssist", "2026-12-01T10:00:00.000000Z", "2026-12-01T10:00:09.500000Z"),
        Span("invoke_agent core_assistant", "2026-12-01T10:00:00.100000Z", "2026-12-01T10:00:09.400000Z"),
        GenerateSpan("model-b", "2026-12-01T10:00:05.000000Z", "2026-12-01T10:00:09.000000Z", "2000", "300", engine),
        GenerateSpan("model-a", "2026-12-01T10:00:01.000000Z", "2026-12-01T10:00:02.000000Z", "1200", "80", engine),
        Span("DiscoverySearchService/Search", "2026-12-01T10:00:02.500000Z", "2026-12-01T10:00:03.000000Z", $"\"query\": \"{ContentSentinel}\""),
        Span("execute_tool lookup", "2026-12-01T10:00:03.500000Z", "2026-12-01T10:00:04.000000Z", $"\"gen_ai.tool.call.arguments\": \"{ContentSentinel}\""),
        Span("invoke_connector drive", "2026-12-01T10:00:04.200000Z", "2026-12-01T10:00:04.800000Z"));

    private static string Page(string traces, string? next = null) =>
        $$"""{ "traces": [ {{traces}} ]{{(next is null ? "" : $", \"nextPageToken\": \"{next}\"")}} }""";

    private static HttpGeminiTraceRepository Repository(WireMockServer server, ILogger<HttpGeminiTraceRepository>? logger = null) =>
        new(new HttpClient { BaseAddress = new Uri(server.Url + "/") }, new FakeToken(), logger ?? new ListLogger(), GeminiReadPacing.None);

    private static void Respond(WireMockServer server, string body) =>
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet()).RespondWith(Json(body));

    private static IResponseBuilder Json(string body) =>
        Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body);

    private static string Call(string model, string start, string extraLabels) => Span(
        "generate_content " + model, start, "2026-12-01T10:00:09.000000Z",
        $"\"gen_ai.request.model\": \"{model}\", \"cloud.resource.id\": \"{Resource("app-1")}\"" + extraLabels);

    [Fact]
    public async Task Read_TheFinishReasonOfEachCall_AndTheConversationIdOfTheTurn_AreReadFromTheModelCallSpans()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Trace(
            "trace-1",
            Span("AssistantService/StreamAssist", "2026-12-01T10:00:00.000000Z", "2026-12-01T10:00:09.000000Z", "\"gen_ai.conversation.id\": \"root-conv\""),
            Call("model-a", "2026-12-01T10:00:01.000000Z", ", \"gen_ai.conversation.id\": \"conv-1\", \"gen_ai.response.finish_reasons\": \"stop\""),
            Call("model-a", "2026-12-01T10:00:05.000000Z", ", \"gen_ai.conversation.id\": \"conv-1\", \"gen_ai.response.finish_reasons\": \"[\\\"length\\\"]\"")) + ",\n" +
            Trace("trace-2", Call("model-a", "2026-12-01T10:00:01.000000Z", string.Empty))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        var one = result.Traces.Single(t => t.TraceId == "trace-1");
        Assert.Equal("conv-1", one.ConversationId);                                // from the model calls, not the root span
        Assert.Equal(["stop", "length"], one.Steps.Select(s => s.FinishReason));
        var two = result.Traces.Single(t => t.TraceId == "trace-2");
        Assert.Null(two.ConversationId);
        Assert.Null(Assert.Single(two.Steps).FinishReason);                        // not reported is null
    }

    [Fact]
    public async Task Read_ACallsThatDisagreeOnTheConversation_TheEarliestCallSpeaksForTheTurn_InAnyOrder()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Trace(
            "trace-1",
            Call("model-a", "2026-12-01T10:00:05.000000Z", ", \"gen_ai.conversation.id\": \"conv-late\""),
            Call("model-a", "2026-12-01T10:00:01.000000Z", ", \"gen_ai.conversation.id\": \"conv-early\""))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal("conv-early", Assert.Single(result.Traces).ConversationId);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("<b>x</b>")]
    public async Task Read_AConversationIdThatIsNotAPlainId_IsNotKept(string id)
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Trace("trace-1", Call("model-a", "2026-12-01T10:00:01.000000Z", $", \"gen_ai.conversation.id\": \"{id}\""))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(result.Traces).ConversationId);
    }

    [Theory]
    [InlineData("stop", "stop")]
    [InlineData("  length ", "length")]
    [InlineData("[\"stop\"]", "stop")]
    [InlineData("[\"stop\",\"length\"]", "stop,length")]
    [InlineData("MAX_TOKENS", "MAX_TOKENS")]
    [InlineData("[]", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("a long sentence with spaces that is plainly not a finish reason", null)]
    [InlineData("<script>", null)]
    [InlineData("[\"stop\"", null)]
    [InlineData("{\"a\":1}", null)]
    public void NormalizeFinishReason_KeepsOnlyAShortPlainWord(string? raw, string? expected) =>
        Assert.Equal(expected, HttpGeminiTraceRepository.NormalizeFinishReason(raw));

    [Fact]
    public void NormalizeFinishReason_DropsAnythingLongerThan64Characters() =>
        Assert.Null(HttpGeminiTraceRepository.NormalizeFinishReason(new string('a', 65)));

    [Fact]
    public async Task Read_SendsTheWindowViewFilterAndBearerToken()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn()));

        await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        var request = Assert.Single(server.LogEntries).RequestMessage!;
        Assert.Equal("GET", request.Method);
        Assert.Equal("Bearer fake-token", request.Headers!["Authorization"].Single());
        Assert.Equal("COMPLETE", request.Query!["view"].Single());
        Assert.Equal("100", request.Query["pageSize"].Single());
        Assert.Equal("span:generate_content", request.Query["filter"].Single());
        Assert.Equal("2026-12-01T00:00:00Z", request.Query["startTime"].Single());
        Assert.Equal("2026-12-02T00:00:00Z", request.Query["endTime"].Single());
    }

    [Fact]
    public async Task Read_ReducesATurnToItsStepsInTheOrderTheyStarted_WithTokensOnModelCallsOnly()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn()));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        var trace = Assert.Single(result.Traces);
        Assert.Equal("trace-1", trace.TraceId);
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), trace.StartedAt);   // the root span's start
        Assert.Equal(9500, trace.DurationMs);
        Assert.Equal(
            ["model-a", "DiscoverySearchService/Search", "execute_tool lookup", "invoke_connector drive", "model-b"],
            trace.Steps.Select(s => s.Name));
        Assert.Equal(
            [TurnStepKind.GenerateContent, TurnStepKind.Search, TurnStepKind.ExecuteTool, TurnStepKind.InvokeConnector, TurnStepKind.GenerateContent],
            trace.Steps.Select(s => s.Kind));
        var first = trace.Steps[0];
        Assert.Equal((1200L, 80L, 1000L), (first.InputTokens, first.OutputTokens, first.DurationMs));
        Assert.Equal(DateTimeKind.Utc, first.StartedAt!.Value.Kind);
        Assert.Null(trace.Steps[1].InputTokens);   // a search or tool step carries no tokens
        Assert.Equal((2000L, 300L), (trace.Steps[4].InputTokens, trace.Steps[4].OutputTokens));
        Assert.Equal(0, result.OtherAppTraces);
        Assert.Equal(0, result.SkippedTraces);
    }

    [Fact]
    public async Task Read_TheSameSpansInAnyOrder_GiveTheSameSteps_EvenWhenTheyStartTogether()
    {
        // Two parallel model calls and a tool that all start at the same moment; Cloud Trace promises no order.
        var a = GenerateSpan("model-a", "2026-12-01T10:00:01Z", "2026-12-01T10:00:02Z", "100", "10");
        var b = GenerateSpan("model-b", "2026-12-01T10:00:01Z", "2026-12-01T10:00:02Z", "200", "20");
        var tool = Span("execute_tool lookup", "2026-12-01T10:00:01Z", "2026-12-01T10:00:01.5Z");

        async Task<IReadOnlyList<string>> Names(params string[] spans)
        {
            using var server = WireMockServer.Start();
            Respond(server, Page(Trace("trace-1", spans)));
            var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);
            return [.. result.Traces[0].Steps.Select(s => $"{s.Kind}:{s.Name}:{s.InputTokens}")];
        }

        var forward = await Names(a, b, tool);
        Assert.Equal(forward, await Names(tool, b, a));
        Assert.Equal(forward, await Names(b, a, tool));
        Assert.Equal(3, forward.Count);
    }

    [Fact]
    public async Task Read_NeverCopiesAnyLabelOtherThanTheAllowlist()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn()));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        foreach (var step in result.Traces.SelectMany(t => t.Steps))
        {
            Assert.DoesNotContain(ContentSentinel, step.Name, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(
            typeof(TraceStep).GetProperties().Select(p => p.Name).Concat(typeof(TurnTrace).GetProperties().Select(p => p.Name)),
            name => name.Contains("Label", StringComparison.OrdinalIgnoreCase) || name.Contains("Prompt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Read_FallsBackToTheSpanNameForAModel_AndUnknownWhenThereIsNone()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Trace(
            "trace-1",
            Span("generate_content model-from-name", "2026-12-01T10:00:01Z", "2026-12-01T10:00:02Z"),
            Span("generate_content", "2026-12-01T10:00:03Z", "2026-12-01T10:00:04Z"))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["model-from-name", "unknown"], result.Traces[0].Steps.Select(s => s.Name));
        Assert.All(result.Traces[0].Steps, s => Assert.Null(s.InputTokens));   // a missing count is null, not zero
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 1, DateTimeKind.Utc), result.Traces[0].StartedAt);   // no root span: the earliest span
        Assert.Null(result.Traces[0].DurationMs);
    }

    [Theory]
    [InlineData("\"12\"", 12L)]
    [InlineData("12", 12L)]
    [InlineData("\"-5\"", null)]
    [InlineData("\"1.5\"", null)]
    [InlineData("1.5", null)]
    [InlineData("\"abc\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("null", null)]
    [InlineData("true", null)]
    public async Task Read_ATokenCountThatIsNotAWholeNonNegativeNumber_IsNoCount(string raw, long? expected)
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Trace(
            "trace-1",
            $$"""{ "name": "generate_content m", "startTime": "2026-12-01T10:00:01Z", "endTime": "2026-12-01T10:00:02Z", "labels": { "gen_ai.usage.input_tokens": {{raw}} } }""")));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.Traces[0].Steps[0].InputTokens);
    }

    [Fact]
    public async Task Read_DropsTracesOfAnotherApp_ButKeepsOnesThatNameNoApp()
    {
        using var server = WireMockServer.Start();
        var noApp = Trace("trace-3", Span("generate_content m", "2026-12-01T10:00:01Z", "2026-12-01T10:00:02Z"));
        Respond(server, Page(Turn("trace-1") + "," + Turn("trace-2", engine: "app-2") + "," + noApp));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-1", "trace-3"], result.Traces.Select(t => t.TraceId));
        Assert.Equal(1, result.OtherAppTraces);
    }

    [Fact]
    public async Task Read_CleansRawControlCharactersBeforeParsing()
    {
        using var server = WireMockServer.Start();
        // A real tab and newline inside a label value, which a strict JSON parser rejects.
        var body = Page(Trace(
            "trace-1",
            GenerateSpan("model-a", "2026-12-01T10:00:01Z", "2026-12-01T10:00:02Z", "10", "2").Replace(ContentSentinel, "line one\n\tline two")));
        Respond(server, body);

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal("model-a", Assert.Single(Assert.Single(result.Traces).Steps).Name);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("-leading")]
    public async Task Read_ATraceWhoseIdIsNotAPlainId_IsSkipped(string id)
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn("trace-ok") + "," + Turn(id)));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-ok"], result.Traces.Select(t => t.TraceId));
        Assert.Equal(1, result.SkippedTraces);
    }

    [Fact]
    public async Task Read_ATraceThatComesBackTwice_IsReturnedOnce_WithTheMoreCompleteCopy()
    {
        using var server = WireMockServer.Start();
        var thin = Trace("trace-1", GenerateSpan("model-a", "2026-12-01T10:00:01Z", "2026-12-01T10:00:02Z", "1", "1"));
        Respond(server, Page(thin + "," + Turn("trace-1")));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(5, Assert.Single(result.Traces).Steps.Count);
    }

    [Fact]
    public async Task Read_WithTwoRootSpans_TheEarliestSpeaksForTheTurn_WithItsOwnStartAndLength()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Trace(
            "trace-1",
            Span("AssistantService/StreamAssist", "2026-12-01T10:00:05Z", "2026-12-01T10:00:06Z"),
            Span("AssistantService/StreamAssist", "2026-12-01T10:00:01Z", "2026-12-01T10:00:04Z"),
            GenerateSpan("model-a", "2026-12-01T10:00:02Z", "2026-12-01T10:00:03Z", "1", "1"))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        var trace = Assert.Single(result.Traces);
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 1, DateTimeKind.Utc), trace.StartedAt);
        Assert.Equal(3000, trace.DurationMs);
    }

    [Fact]
    public async Task Read_OnlyGenerateContentWithASpaceNamesAModel_AStreamVariantWithoutALabelIsUnknown()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Trace(
            "trace-1",
            Span("generate_content_stream", "2026-12-01T10:00:01Z", "2026-12-01T10:00:02Z"),
            Span("generate_content_stream", "2026-12-01T10:00:03Z", "2026-12-01T10:00:04Z", "\"gen_ai.request.model\": \"model-s\""))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["unknown", "model-s"], result.Traces[0].Steps.Select(s => s.Name));
    }

    [Fact]
    public async Task Read_ALongSpanName_IsTruncatedWithoutSplittingASurrogatePair()
    {
        using var server = WireMockServer.Start();
        var name = "execute_tool " + new string('x', 242) + "\ud83d\ude00tail";   // the emoji straddles the 256-character limit
        Respond(server, Page(Trace("trace-1", Span(name, "2026-12-01T10:00:01Z", "2026-12-01T10:00:02Z"))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        var kept = Assert.Single(result.Traces[0].Steps).Name;
        Assert.True(kept.Length <= 256);
        Assert.False(char.IsHighSurrogate(kept[^1]));
    }

    [Fact]
    public async Task Read_SkipsAndCountsATraceWithNoId()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn("trace-1") + ",{ \"spans\": [] }, 7"));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-1"], result.Traces.Select(t => t.TraceId));
        Assert.Equal(2, result.SkippedTraces);
    }

    [Fact]
    public async Task Read_FollowsThePageToken_AndSendsItBack()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet().WithParam(q => q == null || !q.ContainsKey("pageToken")))
            .RespondWith(Json(Page(Turn("trace-1"), "PAGE_TOKEN_2")));
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet().WithParam(q => q != null && q.TryGetValue("pageToken", out var v) && v.Contains("PAGE_TOKEN_2")))
            .RespondWith(Json(Page(Turn("trace-2"))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-1", "trace-2"], result.Traces.Select(t => t.TraceId));
    }

    [Fact]
    public async Task Read_LaterPagesRepeatTheSameWindowViewAndFilter()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet().WithParam(q => q == null || !q.ContainsKey("pageToken")))
            .RespondWith(Json(Page(Turn("trace-1"), "PAGE_TOKEN_2")));
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet().WithParam(q => q != null && q.ContainsKey("pageToken")))
            .RespondWith(Json(Page(Turn("trace-2"))));

        await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        var requests = server.LogEntries.Select(e => e.RequestMessage!).ToList();
        Assert.Equal(2, requests.Count);
        foreach (var name in new[] { "view", "pageSize", "filter", "startTime", "endTime" })
        {
            Assert.Equal(requests[0].Query![name].Single(), requests[1].Query![name].Single());
        }
    }

    [Fact]
    public async Task Read_AnEmptyPageThatCarriesAToken_KeepsGoing()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet().WithParam(q => q == null || !q.ContainsKey("pageToken")))
            .RespondWith(Json("""{ "nextPageToken": "PAGE_TOKEN_2" }"""));
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet().WithParam(q => q != null && q.ContainsKey("pageToken")))
            .RespondWith(Json(Page(Turn("trace-2"))));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-2"], result.Traces.Select(t => t.TraceId));
    }

    [Fact]
    public async Task Read_OddSpansAndLabels_AreIgnoredNotFatal()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(
            """{ "traceId": "trace-1", "spans": [ 5, "text", { "name": 7 }, { "name": "generate_content m", "labels": "not an object" }, { "name": "generate_content n", "labels": { "gen_ai.request.model": 3 } } ] }"""
            + ",{ \"traceId\": \"trace-2\", \"spans\": \"none\" }"));

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Equal(["trace-1", "trace-2"], result.Traces.Select(t => t.TraceId));
        Assert.Equal(["m", "n"], result.Traces[0].Steps.Select(s => s.Name));   // a non-string model label is no label: the span name is used
        Assert.Empty(result.Traces[1].Steps);
    }

    [Fact]
    public async Task Read_ATooManyRequestsAnswer_ThrowsRatherThanReturningAPartialWindow()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet()).RespondWith(Response.Create().WithStatusCode(429));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("429", error.Message);
    }

    [Fact]
    public async Task Read_AWindowInLocalOrUnspecifiedKind_IsSentAsUtc()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn()));
        var unspecified = DateTime.SpecifyKind(From, DateTimeKind.Unspecified);
        var local = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(To, TimeZoneInfo.Local), DateTimeKind.Local);

        await Repository(server).ListTurnTracesAsync(Credential(), unspecified, local, TestContext.Current.CancellationToken);

        var request = Assert.Single(server.LogEntries).RequestMessage!;
        Assert.Equal("2026-12-01T00:00:00Z", request.Query!["startTime"].Single());
        Assert.Equal("2026-12-02T00:00:00Z", request.Query["endTime"].Single());
    }

    [Fact]
    public async Task Read_ACancelledToken_StopsTheRead()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn()));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Repository(server).ListTurnTracesAsync(Credential(), From, To, cts.Token));
    }

    [Fact]
    public async Task Read_ABodyThatFailsToParse_NeverEchoesLabelContentFromIt()
    {
        using var server = WireMockServer.Start();
        Respond(server, "{ \"traces\": [ { \"traceId\": \"t\", \"spans\": [ { \"labels\": { \"gen_ai.prompt\": \"" + ContentSentinel + "\" ");   // truncated JSON

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.DoesNotContain(ContentSentinel, error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task Read_ARepeatedPageToken_IsRefused_NotLoopedOn()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn(), "SAME_TOKEN"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("repeated a page token", error.Message);
        Assert.DoesNotContain("SAME_TOKEN", error.Message);
    }

    [Fact]
    public async Task Read_ABlankPageToken_IsRefused()
    {
        using var server = WireMockServer.Start();
        Respond(server, Page(Turn(), "  "));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Read_NoTracesKey_IsAnEmptyWindow()
    {
        using var server = WireMockServer.Start();
        Respond(server, "{}");

        var result = await Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.Empty(result.Traces);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("")]
    public async Task Read_ABodyThatIsNotATraceList_IsRefused_WithoutEchoingIt(string body)
    {
        using var server = WireMockServer.Start();
        Respond(server, body);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("refusing to return a partial window", error.Message);
        if (body.Length > 0)
        {
            Assert.DoesNotContain(body, error.Message);
        }
    }

    [Theory]
    [InlineData(401, "cloudtrace.user")]
    [InlineData(403, "cloudtrace.user")]
    [InlineData(404, "DiscoveryEngineProjectId")]
    [InlineData(400, "DiscoveryEngineProjectId")]
    public async Task Read_AnErrorStatus_SaysWhatToCheck(int status, string expected)
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet()).RespondWith(Response.Create().WithStatusCode(status).WithBody("SENTINEL-ERROR-BODY"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken));

        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("SENTINEL-ERROR-BODY", error.Message);
    }

    [Fact]
    public async Task Read_AServerError_ThrowsRatherThanReturningAPartialWindow()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet()).RespondWith(Response.Create().WithStatusCode(500));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Repository(server).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(null, "proj-1")]
    [InlineData("app-1", null)]
    [InlineData("", "proj-1")]
    public async Task Read_WithoutTheTurnSettings_SaysItIsNotSetUp_AndSendsNothing(string? app, string? project)
    {
        using var server = WireMockServer.Start();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnTracesAsync(Credential(app: app, project: project), From, To, TestContext.Current.CancellationToken));

        Assert.Contains("not set up", error.Message);
        Assert.Empty(server.LogEntries);
    }

    [Theory]
    [InlineData("p/q")]
    [InlineData("p?x=1")]
    [InlineData("p\n")]
    public async Task Read_AProjectIdThatCouldChangeTheUrl_IsRefusedBeforeAnyRequest(string project)
    {
        using var server = WireMockServer.Start();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).ListTurnTracesAsync(Credential(project: project), From, To, TestContext.Current.CancellationToken));

        Assert.Empty(server.LogEntries);
    }

    [Fact]
    public async Task Read_AnEmptyBackwardsOrOverLongWindow_IsRefused()
    {
        using var server = WireMockServer.Start();
        var repository = Repository(server);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(() => repository.ListTurnTracesAsync(Credential(), From, From, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.ListTurnTracesAsync(Credential(), To, From, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.ListTurnTracesAsync(Credential(), From, From.AddDays(31), ct));
        Assert.Empty(server.LogEntries);

        Respond(server, Page(Turn()));
        await repository.ListTurnTracesAsync(Credential(), From, From.AddDays(30), ct);   // exactly the retention is allowed
    }

    [Fact]
    public async Task Read_WritesNoContentTokenOrAppToAnyLogLine()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet().WithParam(q => q == null || !q.ContainsKey("pageToken")))
            .RespondWith(Json(Page(Turn("trace-1"), "SECRET_PAGE_TOKEN")));
        server.Given(Request.Create().WithPath("/v1/projects/proj-1/traces").UsingGet().WithParam(q => q != null && q.TryGetValue("pageToken", out var v) && v.Contains("SECRET_PAGE_TOKEN")))
            .RespondWith(Json(Page(Turn("trace-2"))));
        var logger = new ListLogger();

        await Repository(server, logger).ListTurnTracesAsync(Credential(), From, To, TestContext.Current.CancellationToken);

        Assert.NotEmpty(logger.Lines);
        foreach (var line in logger.Lines)
        {
            Assert.DoesNotContain(ContentSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET_PAGE_TOKEN", line, StringComparison.Ordinal);
            Assert.DoesNotContain("fake-token", line, StringComparison.Ordinal);
            Assert.DoesNotContain("app-1", line, StringComparison.Ordinal);
            Assert.DoesNotContain("trace-1", line, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("a\tb\nc", "a b c")]
    [InlineData("plain", "plain")]
    [InlineData("", "")]
    public void CleanControlCharacters_ReplacesEachWithASpace(string input, string expected) =>
        Assert.Equal(expected, HttpGeminiTraceRepository.CleanControlCharacters(input));

    [Fact]
    public void TryMap_AnObjectThatIsNotATrace_IsNull()
    {
        var map = HttpGeminiTraceRepository.TryMap(JsonDocument.Parse("[1]").RootElement, "app-1", out var other);

        Assert.Null(map);
        Assert.False(other);
    }

    private sealed class FakeToken : IGeminiAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(GeminiCredential credential, CancellationToken cancellationToken = default) =>
            Task.FromResult("fake-token");
    }

    private sealed class ListLogger : ILogger<HttpGeminiTraceRepository>
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines => _lines;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Add(formatter(state, exception));
    }
}

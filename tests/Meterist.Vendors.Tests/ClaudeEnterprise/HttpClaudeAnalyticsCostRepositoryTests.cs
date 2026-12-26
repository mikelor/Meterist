using Meterist.Core.Vendors;
using Meterist.Vendors.ClaudeEnterprise;
using Microsoft.Extensions.Logging.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Meterist.Vendors.Tests.ClaudeEnterprise;

/// <summary>
/// Response bodies follow the real /analytics/cost shape captured 2026-11-20 (a <c>group</c> object per
/// row holding the requested dimensions, a <c>cost</c> object with cents-denominated string amounts),
/// with every identifier and figure replaced.
/// </summary>
public class HttpClaudeAnalyticsCostRepositoryTests
{
    private const string Key = "sk-ant-analytics-test-key";
    private const string CostPath = "/v1/organizations/analytics/cost";

    private static readonly DateRange OneDay = new(new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 20));

    [Fact]
    public async Task Query_SendsTheBetaHeaderAndRequiredParameters_AndMapsEveryField()
    {
        using var server = WireMockServer.Start();
        Respond(server, """
            {
              "data": [
                {
                  "starting_at": "2026-07-20T05:30:00Z", "ending_at": "2026-07-21T05:30:00Z",
                  "group": {
                    "actor": { "type": "user_actor", "user_id": "user_01Abc", "email_address": "jane@example.test",
                               "name": "Jane Example", "deleted": false },
                    "product": "claude_code", "model": null, "workspace_id": null
                  },
                  "cost": { "currency": "USD", "amount": "12345.000000", "list_amount": "15000.000000", "requests": 77 }
                }
              ],
              "has_more": false, "next_page": null, "data_refreshed_at": "2026-11-20T16:47:03Z"
            }
            """);

        var rows = await CreateRepository(server).QueryUserCostRowsAsync(Key, OneDay, TestContext.Current.CancellationToken);

        var row = Assert.Single(rows);
        // A non-midnight timestamp still resolves to its calendar date.
        Assert.Equal(new DateOnly(2026, 7, 20), row[ClaudeAnalyticsCostRowFields.RecordDate]);
        Assert.Equal(123.45m, row[ClaudeAnalyticsCostRowFields.AmountUsd]);   // 12345 cents
        Assert.Equal("user_01Abc", row[ClaudeAnalyticsCostRowFields.UserId]);
        Assert.Equal("jane@example.test", row[ClaudeAnalyticsCostRowFields.UserEmail]);   // email_address, not email
        Assert.Equal("Jane Example", row[ClaudeAnalyticsCostRowFields.UserName]);
        Assert.Equal("claude_code", row[ClaudeAnalyticsCostRowFields.Product]);
        Assert.Equal(77L, row[ClaudeAnalyticsCostRowFields.Requests]);
        Assert.Equal("user_actor", row[ClaudeAnalyticsCostRowFields.ActorType]);
        Assert.Equal(false, row[ClaudeAnalyticsCostRowFields.ActorDeleted]);

        var request = Assert.Single(server.LogEntries).RequestMessage!;
        Assert.Equal("2023-06-01", request.Headers!["anthropic-version"].Single());
        Assert.Equal("analytics-usage-cost-2026-08-24", request.Headers["anthropic-beta"].Single());
        Assert.Equal(Key, request.Headers["x-api-key"].Single());

        var url = request.Url!;
        Assert.Contains("starting_at=2026-07-20T00%3A00%3A00Z", url);
        Assert.Contains("ending_at=2026-07-21T00%3A00%3A00Z", url);   // explicit, exclusive end
        Assert.Contains("time_bucket_width=1d", url);
        Assert.Contains("group_by%5B%5D=actor", url);
        Assert.Contains("group_by%5B%5D=product", url);
        // Every actor is requested so the daily total counts all cost, not only people's.
        Assert.DoesNotContain("actor_types", url);
    }

    [Fact]
    public async Task Query_KeepsRowsWithNoActorOrRequests()
    {
        using var server = WireMockServer.Start();
        Respond(server, """
            {
              "data": [
                { "starting_at": "2026-07-20T00:00:00Z", "group": { "actor": null, "product": "chat" },
                  "cost": { "amount": "500", "requests": null } }
              ],
              "has_more": false, "next_page": null
            }
            """);

        var row = Assert.Single(
            await CreateRepository(server).QueryUserCostRowsAsync(Key, OneDay, TestContext.Current.CancellationToken));

        Assert.Equal(5m, row[ClaudeAnalyticsCostRowFields.AmountUsd]);
        Assert.Null(row[ClaudeAnalyticsCostRowFields.UserId]);
        Assert.Null(row[ClaudeAnalyticsCostRowFields.ActorType]);
        Assert.Null(row[ClaudeAnalyticsCostRowFields.Requests]);
    }

    [Fact]
    public async Task Query_FollowsTheCursor_RepeatingEveryOtherParameter()
    {
        using var server = WireMockServer.Start();
        server
            .Given(Request.Create().WithPath(CostPath).UsingGet().WithParam("page", WireMock.Matchers.MatchBehaviour.RejectOnMatch))
            .RespondWith(Json("""
                { "data": [ { "starting_at": "2026-07-20T00:00:00Z", "group": { "product": "chat" }, "cost": { "amount": "100" } } ],
                  "has_more": true, "next_page": "cursor/with+odd=chars" }
                """));
        server
            .Given(Request.Create().WithPath(CostPath).UsingGet().WithParam("page", "cursor/with+odd=chars"))
            .RespondWith(Json("""
                { "data": [ { "starting_at": "2026-07-20T00:00:00Z", "group": { "product": "cowork" }, "cost": { "amount": "200" } } ],
                  "has_more": false, "next_page": null }
                """));

        var rows = await CreateRepository(server).QueryUserCostRowsAsync(Key, OneDay, TestContext.Current.CancellationToken);

        Assert.Equal(["chat", "cowork"], rows.Select(r => (string?)r[ClaudeAnalyticsCostRowFields.Product]));
        var second = server.LogEntries.Last().RequestMessage!.Url!;
        Assert.Contains("group_by%5B%5D=actor", second);   // a cursor is bound to its query
        Assert.Contains("ending_at=2026-07-21", second);
    }

    [Fact]
    public async Task Query_ChunksALongPeriodIntoWindowsOfAtMost31Days_EachWithAnExplicitEnd()
    {
        using var server = WireMockServer.Start();
        Respond(server, """{ "data": [], "has_more": false, "next_page": null }""");

        // 35 days: 2026-06-01 to 2026-07-05 inclusive.
        await CreateRepository(server).QueryUserCostRowsAsync(
            Key, new DateRange(new DateOnly(2026, 6, 1), new DateOnly(2026, 7, 5)), TestContext.Current.CancellationToken);

        var urls = server.LogEntries.Select(e => e.RequestMessage!.Url!).ToList();
        Assert.Equal(2, urls.Count);
        Assert.Contains("starting_at=2026-06-01T00%3A00%3A00Z", urls[0]);
        Assert.Contains("ending_at=2026-07-02T00%3A00%3A00Z", urls[0]);   // 31 days later
        Assert.Contains("starting_at=2026-07-02T00%3A00%3A00Z", urls[1]);
        Assert.Contains("ending_at=2026-07-06T00%3A00%3A00Z", urls[1]);   // the day after the period end
    }

    [Fact]
    public async Task Query_ClampsAStartBeforeTheEarliestAllowedDate()
    {
        using var server = WireMockServer.Start();
        Respond(server, """{ "data": [], "has_more": false, "next_page": null }""");

        // The earliest day the API accepts moves with the clock (the later of 2026-01-01 and 365 days ago), so a fixed date here
        // would start failing in January 2027. The rule itself is pinned with a fixed clock in ClaudeAnalyticsLookbackTests.
        var earliest = ClaudeAnalyticsLookback.EarliestAllowedStart(DateTime.UtcNow);

        await CreateRepository(server).QueryUserCostRowsAsync(
            Key, new DateRange(earliest.AddDays(-12), earliest.AddDays(2)), TestContext.Current.CancellationToken);

        Assert.Contains($"starting_at={earliest:yyyy-MM-dd}T00%3A00%3A00Z", server.LogEntries.First().RequestMessage!.Url!);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"   \"")]
    public async Task Query_HasMoreWithNoUsableCursor_FailsInsteadOfReturningAPartialMonth(string cursor)
    {
        using var server = WireMockServer.Start();
        Respond(server, $$"""
            { "data": [ { "starting_at": "2026-07-20T00:00:00Z", "group": {}, "cost": { "amount": "100" } } ],
              "has_more": true, "next_page": {{cursor}} }
            """);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRepository(server).QueryUserCostRowsAsync(Key, OneDay, TestContext.Current.CancellationToken));

        Assert.Contains("partial", ex.Message);
        Assert.Single(server.LogEntries);   // no second request with an empty page parameter
    }

    [Fact]
    public async Task Query_ARepeatedCursor_FailsInsteadOfLooping()
    {
        using var server = WireMockServer.Start();
        Respond(server, """
            { "data": [ { "starting_at": "2026-07-20T00:00:00Z", "group": {}, "cost": { "amount": "100" } } ],
              "has_more": true, "next_page": "same" }
            """);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRepository(server).QueryUserCostRowsAsync(Key, OneDay, TestContext.Current.CancellationToken));

        Assert.Contains("already returned", ex.Message);
        Assert.Equal(2, server.LogEntries.Count());
    }

    // ---- Coverage: which days a response is complete and fresh enough to replace stored per-person rows for ----

    private static readonly DateRange ThreeDays = new(new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 22));

    [Fact]
    public async Task Pull_ADayThatEndedBeforeTheRefreshIsCovered_AndADayStillInProgressIsNot()
    {
        using var server = WireMockServer.Start();
        Respond(server, Body("2026-07-21T10:00:00Z", Row("2026-07-20", "100")));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        // 07-20 ended at 07-21T00:00Z, before the refresh; 07-21 ends at 07-22T00:00Z, after it.
        Assert.Equal([new DateOnly(2026, 7, 20)], pull.CoveredDays);
        Assert.Single(pull.Rows);
        var note = Assert.Single(pull.Notes);
        Assert.Contains("2026-07-21 10:00Z", note);
        Assert.Contains("replaced for 1 day(s)", note);
        Assert.Contains("2 day(s) left as stored", note);
    }

    [Fact]
    public async Task Pull_ADayWithNoRows_InsideAFreshWindow_IsCovered_BecauseItWasEmpty()
    {
        using var server = WireMockServer.Start();
        Respond(server, Body("2026-07-23T00:00:00Z", Row("2026-07-20", "100")));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        Assert.Equal(ThreeDays.EnumerateDays(), pull.CoveredDays!.Order());
        Assert.DoesNotContain("left as stored", Assert.Single(pull.Notes));
    }

    [Fact]
    public async Task Pull_AWindowWithNoDataAndNoRefreshTime_CoversNothing()
    {
        using var server = WireMockServer.Start();
        Respond(server, """{ "data": [], "has_more": false, "next_page": null, "data_refreshed_at": null }""");

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        Assert.Empty(pull.Rows);
        Assert.Empty(pull.CoveredDays!);
        Assert.Contains("gave no refresh time", Assert.Single(pull.Notes));
    }

    [Fact]
    public async Task Pull_AResponseWithNoDataList_CoversNothing_EvenWithARefreshTime()
    {
        using var server = WireMockServer.Start();
        Respond(server, """{ "has_more": false, "next_page": null, "data_refreshed_at": "2026-12-01T00:00:00Z" }""");

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        Assert.Empty(pull.Rows);
        Assert.Empty(pull.CoveredDays!);
        Assert.Contains("did not come back whole", Assert.Single(pull.Notes));
    }

    [Fact]
    public async Task Pull_ARowWithAnUnreadableDay_IsStillSkipped_ButNothingInTheWindowIsCoveredOrTrusted()
    {
        using var server = WireMockServer.Start();
        Respond(server, Body(
            "2026-12-01T00:00:00Z",
            Row("2026-07-20", "100"),
            """{ "starting_at": "not a date", "group": {}, "cost": { "amount": "999" } }""",
            """{ "group": {}, "cost": { "amount": "999" } }"""));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        Assert.Equal(1m, Assert.Single(pull.Rows)[ClaudeAnalyticsCostRowFields.AmountUsd]);
        Assert.Empty(pull.CoveredDays!);
        // Its day is unknown, so any day in the window may be short of it: no per-person rows for any of them.
        Assert.Equal(ThreeDays.EnumerateDays(), pull.UnreliableDays!.Order());
        Assert.Contains("3 day(s) held back", Assert.Single(pull.Notes));
    }

    [Fact]
    public async Task Pull_ARowWithNoAmount_IsStillAZeroDollarRowForTheDailyTotal_ButItsDayIsNeitherCoveredNorTrusted()
    {
        using var server = WireMockServer.Start();
        Respond(server, Body(
            "2026-12-01T00:00:00Z",
            Row("2026-07-20", "100"),
            """{ "starting_at": "2026-07-21T00:00:00Z", "group": { "product": "chat" }, "cost": { "requests": 3 } }"""));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        Assert.Equal(2, pull.Rows.Count);
        Assert.Equal(0m, pull.Rows.Single(r => (DateOnly)r[ClaudeAnalyticsCostRowFields.RecordDate]! == new DateOnly(2026, 7, 21))
            [ClaudeAnalyticsCostRowFields.AmountUsd]);
        Assert.Equal([new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 22)], pull.CoveredDays!.Order());
        // Only that day is held back from per-person rows, so a $0 row cannot be written over a real stored figure.
        Assert.Equal([new DateOnly(2026, 7, 21)], pull.UnreliableDays);
        Assert.Contains("1 day(s) held back", Assert.Single(pull.Notes));
    }

    [Fact]
    public async Task Pull_ADamagedWindowHoldsBackOnlyItsOwnDays()
    {
        using var server = WireMockServer.Start();
        // Two windows (2026-06-01 to 2026-07-05). The first has a row whose day cannot be read; the second is clean and fresh.
        server
            .Given(Request.Create().WithPath(CostPath).UsingGet().WithParam("starting_at", "2026-06-01T00:00:00Z"))
            .RespondWith(Json(Body(
                "2026-08-01T00:00:00Z", Row("2026-06-02", "100"), """{ "starting_at": "garbage", "group": {}, "cost": { "amount": "5" } }""")));
        server
            .Given(Request.Create().WithPath(CostPath).UsingGet().WithParam("starting_at", "2026-07-02T00:00:00Z"))
            .RespondWith(Json(Body("2026-08-01T00:00:00Z", Row("2026-07-03", "100"))));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(
            Key, new DateRange(new DateOnly(2026, 6, 1), new DateOnly(2026, 7, 5)), TestContext.Current.CancellationToken);

        var unreliable = pull.UnreliableDays!.Order().ToList();
        Assert.Equal(31, unreliable.Count);
        Assert.Equal(new DateOnly(2026, 6, 1), unreliable.First());
        Assert.Equal(new DateOnly(2026, 7, 1), unreliable.Last());
        // The clean window is still covered in full.
        Assert.Equal(4, pull.CoveredDays!.Count);
        Assert.Equal(new DateOnly(2026, 7, 2), pull.CoveredDays.Min());
    }

    [Theory]
    [InlineData("\"yesterday\"")]
    [InlineData("null")]
    public async Task Pull_APageWithRowsButNoUsableRefreshTime_CoversNothing(string refreshedAt)
    {
        using var server = WireMockServer.Start();
        Respond(server, $$"""
            { "data": [ {{Row("2026-07-20", "100")}} ], "has_more": false, "next_page": null, "data_refreshed_at": {{refreshedAt}} }
            """);

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        Assert.Single(pull.Rows);
        Assert.Empty(pull.CoveredDays!);
        // The rows themselves are fine; only freshness is unknown, so per-person rows still go in as before (no days held back).
        Assert.Empty(pull.UnreliableDays!);
    }

    [Fact]
    public async Task Pull_TheOldestRefreshAcrossPagesLimitsTheCoveredDays()
    {
        using var server = WireMockServer.Start();
        server
            .Given(Request.Create().WithPath(CostPath).UsingGet().WithParam("page", WireMock.Matchers.MatchBehaviour.RejectOnMatch))
            .RespondWith(Json($$"""
                { "data": [ {{Row("2026-07-20", "100")}} ], "has_more": true, "next_page": "p2", "data_refreshed_at": "2026-07-23T00:00:00Z" }
                """));
        server
            .Given(Request.Create().WithPath(CostPath).UsingGet().WithParam("page", "p2"))
            .RespondWith(Json($$"""
                { "data": [ {{Row("2026-07-21", "200")}} ], "has_more": false, "next_page": null, "data_refreshed_at": "2026-07-21T10:00:00Z" }
                """));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        Assert.Equal(2, pull.Rows.Count);
        Assert.Equal([new DateOnly(2026, 7, 20)], pull.CoveredDays);
    }

    [Fact]
    public async Task Pull_EachWindowIsJudgedOnItsOwn()
    {
        using var server = WireMockServer.Start();
        // 2026-06-01 to 2026-07-05 is two windows. The first comes back fresh, the second has nothing and no refresh time.
        server
            .Given(Request.Create().WithPath(CostPath).UsingGet().WithParam("starting_at", "2026-06-01T00:00:00Z"))
            .RespondWith(Json(Body("2026-08-01T00:00:00Z", Row("2026-06-02", "100"))));
        server
            .Given(Request.Create().WithPath(CostPath).UsingGet().WithParam("starting_at", "2026-07-02T00:00:00Z"))
            .RespondWith(Json("""{ "data": [], "has_more": false, "next_page": null, "data_refreshed_at": null }"""));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(
            Key, new DateRange(new DateOnly(2026, 6, 1), new DateOnly(2026, 7, 5)), TestContext.Current.CancellationToken);

        Assert.Equal(31, pull.CoveredDays!.Count);
        Assert.Equal(new DateOnly(2026, 6, 1), pull.CoveredDays.Min());
        Assert.Equal(new DateOnly(2026, 7, 1), pull.CoveredDays.Max());
        Assert.Contains("4 day(s) left as stored", Assert.Single(pull.Notes));
    }

    [Fact]
    public async Task Pull_ClampedDaysAreNeverCovered_AndThePullSaysWhereItReallyStarted()
    {
        // The earliest day the API accepts moves with the clock, so the period is built from the same rule the client uses.
        var earliest = ClaudeAnalyticsLookback.EarliestAllowedStart(DateTime.UtcNow);

        var period = new DateRange(earliest.AddDays(-2), earliest.AddDays(1));
        using var server = WireMockServer.Start();
        Respond(server, Body(DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-ddTHH:mm:ssZ"), Row(earliest.AddDays(1).ToString("yyyy-MM-dd"), "100")));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, period, TestContext.Current.CancellationToken);

        // The API cannot be asked about the days before that, so a stored row for them is not something this response can
        // speak for, however fresh it is.
        var covered = Assert.IsAssignableFrom<IReadOnlyCollection<DateOnly>>(pull.CoveredDays);
        Assert.NotEmpty(covered);
        Assert.DoesNotContain(covered, day => day < earliest);

        // And the extractor is told, so it does not fill those two days in as empty. The run output says so too.
        Assert.Equal(earliest, pull.EffectiveStart);
        Assert.Contains(pull.Notes, n => n.Contains("2 day(s) from") && n.Contains("before the earliest day the API accepts"));
    }

    [Fact]
    public async Task Pull_WithoutAClamp_StartsAtThePeriodStart_AndHasNoSkippedDaysNote()
    {
        using var server = WireMockServer.Start();
        Respond(server, Body("2026-07-23T00:00:00Z", Row("2026-07-20", "100")));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        Assert.Equal(ThreeDays.Start, pull.EffectiveStart);
        Assert.DoesNotContain(pull.Notes, n => n.Contains("before the earliest day the API accepts"));
    }

    [Fact]
    public async Task Pull_TheNoteSaysTheOldestWindowWasRefreshed_NotThatTheReportWasRefreshedThrough()
    {
        using var server = WireMockServer.Start();
        Respond(server, Body("2026-07-23T04:10:00Z", Row("2026-07-20", "100")));

        var pull = await CreateRepository(server).QueryUserCostPullAsync(Key, ThreeDays, TestContext.Current.CancellationToken);

        var note = Assert.Single(pull.Notes);
        Assert.Contains("oldest window last refreshed 2026-07-23 04:10Z", note);
        Assert.DoesNotContain("refreshed through", note);
    }

    [Fact]
    public async Task Query_A404_ExplainsTheBetaAndNamesTheFallbackSetting()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath(CostPath).UsingGet()).RespondWith(Response.Create().WithStatusCode(404));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRepository(server).QueryUserCostRowsAsync(Key, OneDay, TestContext.Current.CancellationToken));

        Assert.Contains("beta", ex.Message);
        Assert.Contains("analytics-usage-cost-2026-08-24", ex.Message);
        Assert.Contains("Meterist:ClaudeEnterprise:UseLegacyCostReport", ex.Message);
        Assert.DoesNotContain(Key, ex.Message);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Query_AnAuthFailure_NamesTheScope_WithoutLeakingTheKey(int status)
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath(CostPath).UsingGet()).RespondWith(Response.Create().WithStatusCode(status));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRepository(server).QueryUserCostRowsAsync(Key, OneDay, TestContext.Current.CancellationToken));

        Assert.Contains(status.ToString(), ex.Message);
        Assert.Contains("read:analytics", ex.Message);
        Assert.DoesNotContain(Key, ex.Message);
    }

    // One (day, product) row with a cents amount, as the endpoint returns them.
    private static string Row(string day, string cents) =>
        $$"""{ "starting_at": "{{day}}T00:00:00Z", "group": { "actor": null, "product": "chat" }, "cost": { "amount": "{{cents}}", "requests": 1 } }""";

    private static string Body(string refreshedAt, params string[] rows) =>
        $$"""{ "data": [ {{string.Join(", ", rows)}} ], "has_more": false, "next_page": null, "data_refreshed_at": "{{refreshedAt}}" }""";

    private static void Respond(WireMockServer server, string body) =>
        server.Given(Request.Create().WithPath(CostPath).UsingGet()).RespondWith(Json(body));

    private static IResponseBuilder Json(string body) =>
        Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body);

    private static HttpClaudeAnalyticsCostRepository CreateRepository(WireMockServer server) =>
        new(new HttpClient { BaseAddress = new Uri(server.Url + "/") }, NullLogger<HttpClaudeAnalyticsCostRepository>.Instance);
}

using System.Text.Json;
using Meterist.Core.Models;
using Meterist.Core.Reporting;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Reporting;

/// <summary>The dashboard at the top of the evaluator report: what it works out from the turns, how it draws it, and that the page's script only ever sets text.</summary>
public class TurnDashboardTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AssistantTurnStep Call(int ordinal, string model, long start, long duration, long input = 100, long output = 10) => new()
    {
        Ordinal = ordinal, Kind = TurnStepKind.GenerateContent, Name = model, StartedAt = T0.AddMilliseconds(start), DurationMs = duration, InputTokens = input, OutputTokens = output,
    };

    private static AssistantTurn Turn(
        string trace, string? logged, TurnSelectionMode mode = TurnSelectionMode.Auto, int day = 0, string user = "ann@example.test", string? requested = null,
        long? duration = 5000, string? conversation = null, params AssistantTurnStep[] steps) => new()
    {
        TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = trace, AppId = "app-1", OccurredAt = T0.AddDays(day), StartedAt = steps.Length > 0 ? T0.AddDays(day) : null,
        UserId = user, SelectionMode = mode, AuditModel = logged, RequestedModel = requested, ConversationId = conversation, Traced = steps.Length > 0, DurationMs = steps.Length > 0 ? duration : null,
        CallCount = steps.Count(s => s.Kind == TurnStepKind.GenerateContent), InputTokens = steps.Sum(s => s.InputTokens ?? 0), OutputTokens = steps.Sum(s => s.OutputTokens ?? 0), Steps = [.. steps],
    };

    private static TurnDashboard Build(params AssistantTurn[] turns) => TurnDashboard.Build(turns);

    [Fact]
    public void RanLabel_IsTheOneModel_SeveralModels_NoModelCall_OrNoTrace()
    {
        Assert.Equal("model-a", TurnDashboard.RanLabel(Turn("1", "x", steps: [Call(0, "model-a", 0, 10), Call(1, "model-a", 10, 10)])));
        Assert.Equal(TurnDashboard.SeveralModels, TurnDashboard.RanLabel(Turn("2", "x", steps: [Call(0, "model-a", 0, 10), Call(1, "model-b", 10, 10)])));
        Assert.Equal(TurnDashboard.NoModelCall, TurnDashboard.RanLabel(Turn("3", "x", steps: [new AssistantTurnStep { Ordinal = 0, Kind = TurnStepKind.Search, Name = "s" }])));
        Assert.Equal(TurnDashboard.NoTrace, TurnDashboard.RanLabel(Turn("4", "x")));
    }

    [Fact]
    public void Differs_OnlyWhenOneModelRanAndItIsNotTheLoggedOne()
    {
        Assert.True(TurnDashboard.Differs(Turn("1", "model-flash", steps: [Call(0, "model-pro", 0, 10)])));
        Assert.False(TurnDashboard.Differs(Turn("2", "model-pro", steps: [Call(0, "model-pro", 0, 10)])));
        Assert.False(TurnDashboard.Differs(Turn("3", "model-pro", steps: [Call(0, "model-pro", 0, 10), Call(1, "model-flash", 10, 10)])));   // several: not comparable
        Assert.False(TurnDashboard.Differs(Turn("4", "model-pro")));                                                                          // no trace
        Assert.False(TurnDashboard.Differs(Turn("5", null, steps: [Call(0, "model-pro", 0, 10)])));                                          // the log named none
    }

    [Fact]
    public void TheHeadlineFigures_AreCountedFromTheTurns()
    {
        var d = Build(
            Turn("1", "model-a", conversation: "c1", duration: 10000, steps: [Call(0, "model-a", 0, 10, 100, 10), Call(1, "model-a", 10, 10, 200, 20)]),
            Turn("2", "model-a", user: "bob@example.test", conversation: "c1", duration: 20000, steps: [Call(0, "model-b", 0, 10, 50, 5)]),
            Turn("3", "model-a", mode: TurnSelectionMode.Explicit, conversation: "c2"),
            Turn("4", null));

        var k = d.Kpis;
        Assert.Equal((4, 2, 2, 2, 3), (k.Turns, k.Users, k.Conversations, k.Traced, k.AutoTurns));
        Assert.Equal(1.5, k.AverageCallsPerTurn);
        Assert.Equal((350L, 35L), (k.InputTokens, k.OutputTokens));
        Assert.Equal(10.0, k.MedianTurnSeconds);        // nearest rank over 10 s and 20 s
        Assert.Equal(20.0, k.P95TurnSeconds);
        Assert.Equal((2, 1), (k.ComparableAutoTurns, k.AutoTurnsThatDiffered));   // turn 4 has no trace, so it is not comparable
    }

    [Fact]
    public void AnEmptyWindow_HasNoFigures()
    {
        var d = Build();

        Assert.Equal(0, d.Kpis.Turns);
        Assert.Null(d.Kpis.MedianTurnSeconds);
        Assert.Null(d.Kpis.AverageCallsPerTurn);
        Assert.Empty(d.Grids);
        Assert.Empty(d.Profile);
        Assert.Empty(d.DayMix);
    }

    [Fact]
    public void TheRoutingGrid_CountsLoggedAgainstRan_PerMode_ExplicitByTheModelAskedFor()
    {
        var d = Build(
            Turn("1", "flash", steps: [Call(0, "flash", 0, 1)]),
            Turn("2", "flash", steps: [Call(0, "pro", 0, 1)]),
            Turn("3", "flash", steps: [Call(0, "pro", 0, 1)]),
            Turn("4", "pro", steps: [Call(0, "pro", 0, 1)]),
            Turn("5", "pro"),
            Turn("6", "pro", mode: TurnSelectionMode.Explicit, requested: "flash", steps: [Call(0, "flash", 0, 1)]));

        var auto = d.Grids.Single(g => g.Mode == TurnSelectionMode.Auto);
        Assert.Equal(["flash", "pro"], auto.Rows.OrderBy(r => r).ToList());
        var cell = (string row, string col) => auto.Counts[auto.Rows.ToList().IndexOf(row)][auto.Columns.ToList().IndexOf(col)];
        Assert.Equal(1, cell("flash", "flash"));
        Assert.Equal(2, cell("flash", "pro"));
        Assert.Equal(1, cell("pro", "pro"));
        Assert.Equal(1, cell("pro", TurnDashboard.NoTrace));
        Assert.Equal(5, auto.Turns);

        var explicitGrid = d.Grids.Single(g => g.Mode == TurnSelectionMode.Explicit);
        Assert.Equal("Model asked for", explicitGrid.RowTitle);
        Assert.Equal(["flash"], explicitGrid.Rows);
    }

    [Fact]
    public void MoreThanEightModels_AreFolded_AndTheNamedOrderIsByTurns()
    {
        var turns = new List<AssistantTurn>();
        for (var m = 0; m < 10; m++)
        {
            for (var i = 0; i <= 10 - m; i++)
            {
                turns.Add(Turn($"m{m}-{i}", "logged", steps: [Call(0, $"model-{m}", 0, 1)]));
            }
        }

        var d = TurnDashboard.Build(turns);

        Assert.Equal(TurnDashboard.MaxNamed, d.NamedModels.Count);
        Assert.Equal("model-0", d.NamedModels[0]);                     // the most turns gets the first colour
        Assert.DoesNotContain("model-9", d.MixLabels);
        Assert.Contains(TurnDashboard.OtherLabel, d.MixLabels);
        Assert.Equal(turns.Count, d.DayMix.Sum(x => x.Total));         // nothing lost in the fold
        Assert.Equal(10, d.Profile.Count);                             // the profile still lists every model
    }

    [Fact]
    public void TheModelProfile_GivesMedianAndSlowestCallLengthsAndAverageTokensPerCall()
    {
        var d = Build(
            Turn("1", "a", steps: [Call(0, "model-a", 0, 1000, 100, 10), Call(1, "model-a", 1000, 3000, 300, 30)]),
            Turn("2", "a", steps: [Call(0, "model-a", 0, 2000, 200, 20)]));

        var row = Assert.Single(d.Profile);
        Assert.Equal((2, 3), (row.Turns, row.Calls));
        Assert.Equal(2.0, row.MedianCallSeconds);
        Assert.Equal(3.0, row.P95CallSeconds);
        Assert.Equal(200.0, row.AverageInputTokens);
        Assert.Equal(20.0, row.AverageOutputTokens);
    }

    [Fact]
    public void TheDayMix_HasOneRowPerUtcDay_OldestFirst_WithCountsByLabel()
    {
        var d = Build(
            Turn("1", "a", day: 2, steps: [Call(0, "model-a", 0, 1)]),
            Turn("2", "a", day: 0, steps: [Call(0, "model-a", 0, 1)]),
            Turn("3", "a", day: 0, steps: [Call(0, "model-b", 0, 1)]),
            Turn("4", "a", day: 0));

        Assert.Equal([T0.Date, T0.Date.AddDays(2)], d.DayMix.Select(x => x.Day.ToDateTime(TimeOnly.MinValue)));
        Assert.Equal(3, d.DayMix[0].Total);
        Assert.Equal(1, d.DayMix[0].Counts[TurnDashboard.NoTrace]);
        Assert.Equal(["model-a", "model-b", TurnDashboard.NoTrace], d.MixLabels);   // models first, then the special labels
    }

    [Theory]
    [InlineData(0.5, 2)]
    [InlineData(0.95, 4)]
    [InlineData(0.0, 1)]
    [InlineData(1.0, 4)]
    public void Percentile_IsNearestRank(double fraction, double expected) =>
        Assert.Equal(expected, TurnDashboard.Percentile([4, 1, 3, 2], fraction));

    // ---- the dashboard's HTML ----

    private static string Html(params AssistantTurn[] turns) => TurnDashboardRenderer.Render(TurnDashboard.Build(turns));

    [Fact]
    public void TheDashboard_HasTiles_Grids_AProfile_AndADayChart_WithATableView()
    {
        var html = Html(
            Turn("1", "flash", steps: [Call(0, "pro", 0, 1000)]),
            Turn("2", "pro", day: 1, steps: [Call(0, "pro", 0, 1000)]));

        Assert.Contains("At a glance", html);
        Assert.Contains("kpi-card", html);
        Assert.Contains("class=\"routing\"", html);
        Assert.Contains("cell-differ", html);
        Assert.Contains("cell-match", html);
        Assert.Contains("Each model in recorded calls", html);
        Assert.Contains("<svg class=\"daymix\"", html);
        Assert.Contains("Show these numbers as a table", html);
        Assert.Contains("1 of 2 whose calls used one model", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void ADayChart_HasOneGroupPerDay_WithATooltipOfCounts_AndTheNamedModelsColour()
    {
        var html = Html(
            Turn("1", "a", day: 0, steps: [Call(0, "model-a", 0, 1)]),
            Turn("2", "a", day: 0, steps: [Call(0, "model-a", 0, 1)]),
            Turn("3", "a", day: 1, steps: [Call(0, "model-b", 0, 1)]));

        Assert.Equal(2, CountOf(html, "<g tabindex=\"0\" role=\"img\""));
        Assert.Contains("<title>2026-12-01: 2 turn(s)\nmodel-a: 2</title>", html);
        Assert.Contains("fill=\"var(--series-1)\"", html);            // the model with the most turns takes the first colour
        Assert.Contains("fill=\"var(--series-2)\"", html);
        Assert.Contains("<span class=\"swatch\" style=\"background:var(--series-1)\"></span>model-a", html);   // and the legend names it
    }

    [Fact]
    public void ModelNamesAndLabelsAreHtmlEncoded_EverywhereTheyAppear()
    {
        var html = Html(Turn("1", "<img src=x onerror=alert(1)>", steps: [Call(0, "<script>alert(2)</script>", 0, 1)]));

        Assert.DoesNotContain("<script>alert", html);
        Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("&lt;script&gt;alert(2)&lt;/script&gt;", html);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html);
    }

    [Fact]
    public void AGridCellsShade_IsTheShareOfItsRow()
    {
        var html = Html(
            Turn("1", "a", steps: [Call(0, "model-a", 0, 1)]),
            Turn("2", "a", steps: [Call(0, "model-a", 0, 1)]),
            Turn("3", "a", steps: [Call(0, "model-a", 0, 1)]),
            Turn("4", "a", steps: [Call(0, "model-b", 0, 1)]));

        Assert.Contains("--p:0.75", html);
        Assert.Contains("--p:0.25", html);
    }

    // ---- the whole report ----

    private static TurnReportData Data(params AssistantTurn[] turns) => new()
    {
        TenantId = "t1", VendorName = "Gemini Enterprise", Since = T0, Until = T0.AddDays(2), Turns = turns, GeneratedAt = T0,
    };

    [Fact]
    public void TheReport_PutsTheDashboardFirst_ThenTheFilterBar_AndTheTurns()
    {
        var html = TurnReportRenderer.Render(Data(Turn("t-1", "model-a", conversation: "c1", steps: [Call(0, "model-a", 0, 1000)])));

        var order = new[] { "id=\"dashboard\"", "Which models answered", "class=\"filter-bar\"", "id=\"turns-root\"", "<script>" }
            .Select(m => html.IndexOf(m, StringComparison.Ordinal)).ToList();
        Assert.All(order, i => Assert.True(i >= 0));
        Assert.Equal(order.OrderBy(i => i), order);
    }

    [Fact]
    public void TheFilterBar_ListsTheValuesInTheReport_Encoded()
    {
        var html = TurnReportRenderer.Render(Data(
            Turn("t-1", "model-a", user: "ann@example.test", steps: [Call(0, "model-a", 0, 1)]),
            Turn("t-2", "model-a", user: "<b>mallory</b>@example.test", steps: [Call(0, "model-b", 0, 1)])));

        Assert.Contains("<option value=\"ann@example.test\">ann@example.test</option>", html);
        Assert.Contains("<option value=\"&lt;b&gt;mallory&lt;/b&gt;@example.test\">", html);
        Assert.DoesNotContain("<b>mallory</b>", html);
        Assert.Contains("<option value=\"model-b\">model-b</option>", html);
        Assert.Contains("id=\"f-differs\"", html);
        Assert.Contains("Showing 2 of 2 turns", html);
    }

    [Fact]
    public void TheFilterBar_HasFromAndToDates_LimitedToTheDaysTheReportCovers_InUtc()
    {
        var html = TurnReportRenderer.Render(Data(
            Turn("t-1", "a", day: 0, steps: [Call(0, "model-a", 0, 1)]),
            Turn("t-2", "a", day: 3, steps: [Call(0, "model-a", 0, 1)])));

        Assert.Contains("<input type=\"date\" id=\"f-from\" min=\"2026-12-01\" max=\"2026-12-04\">", html);
        Assert.Contains("<input type=\"date\" id=\"f-to\" min=\"2026-12-01\" max=\"2026-12-04\">", html);
        Assert.Contains("From (UTC date)", html);
        Assert.Contains("To (UTC date)", html);
    }

    [Fact]
    public void TheScript_FiltersByUtcCalendarDays_BothEndsIncluded_AndClearsTheDates()
    {
        var script = TurnReportAssets.Script;

        Assert.Contains("Date.UTC(", script);                       // a day is a UTC day, never the viewer's local one
        Assert.Contains("hi + 86400000", script);                   // the To day is included to its end
        Assert.Contains("Number(d.time) >= lo", script);
        Assert.Contains("Number(d.time) < hi", script);
        Assert.Contains("fromDay.value = ''", script);              // Clear resets them
        Assert.Contains("toDay.value = ''", script);
    }

    [Fact]
    public void EachTurn_IsATbodyWithItsFilterAndSortValues_AHiddenTimelineRow_AndAToggle()
    {
        var html = TurnReportRenderer.Render(Data(Turn("t-1", "model-flash", duration: 7000, steps: [Call(0, "model-pro", 0, 1000, 500, 5)])));

        Assert.Contains("<tbody class=\"turn\" data-user=\"ann@example.test\" data-model=\"model-pro\" data-mode=\"Auto\"", html);
        Assert.Contains("data-differs=\"1\"", html);
        Assert.Contains("data-secs=\"7000\"", html);
        Assert.Contains("data-in=\"500\"", html);
        Assert.Contains("<tr class=\"timeline-row\" hidden><td colspan=\"11\"><div class=\"timeline\"></div></td></tr>", html);
        Assert.Contains("class=\"tl-toggle\" aria-expanded=\"false\"", html);
        Assert.Contains("<noscript>", html);
    }

    [Fact]
    public void TheTimelineData_IsOffsetsFromTheStartOfTheTurn_WithMinusOneForUnknownTiming()
    {
        var turn = Turn("t-1", "a", duration: 9000, steps:
        [
            new AssistantTurnStep { Ordinal = 0, Kind = TurnStepKind.Search, Name = "search", StartedAt = T0.AddMilliseconds(100), DurationMs = 400 },
            Call(1, "model-a", 600, 2500, 300, 30),
            new AssistantTurnStep { Ordinal = 2, Kind = TurnStepKind.ExecuteTool, Name = "tool-without-timing" },
        ]);

        var (json, total) = TurnReportRenderer.TimelineData(turn);
        var rows = JsonDocument.Parse(json).RootElement.EnumerateArray().Select(r => r.EnumerateArray().ToList()).ToList();

        Assert.Equal(9000, total);                                                      // the turn's own length wins when it is longer than every step
        Assert.Equal(["s", "search", "100", "400"], [rows[0][0].GetString()!, rows[0][1].GetString()!, rows[0][2].ToString(), rows[0][3].ToString()]);
        Assert.Equal(["m", "model-a", "600", "2500", "300", "30"], rows[1].Take(6).Select(e => e.ToString()).ToArray());
        Assert.Equal(["t", "tool-without-timing", "-1", "-1"], [rows[2][0].GetString()!, rows[2][1].GetString()!, rows[2][2].ToString(), rows[2][3].ToString()]);
    }

    [Fact]
    public void TheTimelineData_TotalCoversAStepThatRunsPastTheTurnsOwnLength()
    {
        var turn = Turn("t-1", "a", duration: 1000, steps: [Call(0, "model-a", 500, 4000)]);

        Assert.Equal(4500, TurnReportRenderer.TimelineData(turn).TotalMs);
    }

    [Fact]
    public void AStepNameWithMarkupOrQuotes_CannotBreakOutOfTheDataAttribute()
    {
        var html = TurnReportRenderer.Render(Data(Turn("t-1", "a", steps: [Call(0, "x\" onmouseover=\"alert(1)\"><script>alert(2)</script>", 0, 10)])));

        Assert.DoesNotContain("\" onmouseover=\"alert", html);
        Assert.DoesNotContain("<script>alert", html);
        var attribute = html[html.IndexOf("data-steps=\"", StringComparison.Ordinal)..];
        Assert.StartsWith("data-steps=\"[[", attribute);
    }

    [Fact]
    public void TheReport_UsesTheWholeWindowWithANarrowMargin_WhileProseStaysReadable()
    {
        var html = TurnReportRenderer.Render(Data(Turn("t-1", "a", steps: [Call(0, "model-a", 0, 1)])));

        Assert.Contains(".page { max-width: none; padding: 28px 16px 48px; }", html);      // after the shared 1200px reading column, so it wins
        Assert.True(html.IndexOf(".page { max-width: 1200px", StringComparison.Ordinal) < html.IndexOf(".page { max-width: none", StringComparison.Ordinal));
        Assert.Contains(".page .audit-intro, .page .small-note, .page .privacy-banner { max-width: 125ch; }", html);
        Assert.Contains("width: min(2400px, calc(100vw - 112px))", html);                   // the timeline grows with the window
    }

    [Fact]
    public void TheUsersTable_AndTheGroupAndDayHeadings_CarryTheHooksTheFiltersUpdate()
    {
        var html = TurnReportRenderer.Render(Data(
            Turn("t-1", "a", user: "ann@example.test", conversation: "conv-1", steps: [Call(0, "model-a", 0, 1)]),
            Turn("t-2", "a", user: "<b>bob</b>@example.test", steps: [Call(0, "model-a", 0, 1)])));

        Assert.Contains("<tr data-user-row=\"ann@example.test\">", html);
        Assert.Contains("<tr data-user-row=\"&lt;b&gt;bob&lt;/b&gt;@example.test\">", html);
        foreach (var cell in new[] { "u-turns", "u-days", "u-convs", "u-first", "u-last" })
        {
            Assert.Contains($"{cell}\">", html);
        }

        Assert.Contains("data-user=\"ann@example.test\"", html);                  // the group, to find its row
        Assert.Contains("<span class=\"g-stats\">1 turn(s) on 1 day(s) in 1 conversation(s)</span>", html);
        Assert.Contains("<span class=\"d-count\">1</span> turn(s)", html);
        Assert.Contains("data-conv=\"conv-1\"", html);                            // each turn says its conversation, so the count can be redone
        Assert.DoesNotContain("<b>bob</b>", html);
    }

    [Fact]
    public void TheScript_RecountsTheUsersTableAndHeadings_FromTheTurnsThatRemainShowing()
    {
        var script = TurnReportAssets.Script;

        Assert.Contains("function refreshCounts()", script);
        Assert.Contains("refreshCounts();", script);
        Assert.Contains("row.hidden = !u;", script);               // a user with no matching turn leaves the table
        Assert.Contains("if (tb.hidden) { return; }", script);     // only turns that are showing are counted
        Assert.Contains("new Map()", script);                      // user names are keys of a Map, never of a plain object
    }

    [Fact]
    public void TheModelsThatRan_AreOneCallToALine_AndTheLoggedModelStaysOnOneLine()
    {
        var html = TurnReportRenderer.Render(Data(Turn("t-1", "gemini-3.5-flash", steps:
        [
            Call(0, "gemini-3.1-pro-preview", 0, 10, 27500, 991),
            Call(1, "gemini-3.1-pro-preview", 10, 10, 36083, 538),
            Call(2, "gemini-3.1-pro-preview", 20, 10, 78976, 1548),
            Call(3, "gemini-3.1-pro-preview", 30, 10, 138052, 3141),
        ])));

        Assert.Equal(4, CountOf(html, "<div class=\"call\">gemini-3.1-pro-preview"));
        Assert.DoesNotContain("&rarr;", html);                                        // no arrow-joined single line any more
        Assert.Contains("<td class=\"logged\">gemini-3.5-flash</td>", html);
        Assert.Contains(".chain .call, td.logged { white-space: nowrap; }", html);     // a call or a model name never breaks, but the cell can grow taller
        Assert.DoesNotContain(".chain { white-space: nowrap; }", html);
        Assert.Contains("min-width: 14rem; max-width: 40rem", html);                  // the prompt column no longer forces the table wider than a normal window
    }

    [Fact]
    public void ATurnWithNoModelCallSpan_IsLabelledNoModelCallData_NotNoTrace_EverywhereItIsShown()
    {
        var html = TurnReportRenderer.Render(Data(
            Turn("t-1", "model-a", steps: [Call(0, "model-a", 0, 1)]),
            Turn("t-2", "model-a")));

        Assert.Equal("(no model-call data)", TurnDashboard.NoTrace);
        Assert.Contains("With model-call data", html);                              // the tile
        Assert.Contains("1 without (calls and tokens unknown)", html);
        Assert.Contains("<option value=\"(no model-call data)\">", html);            // the model filter
        Assert.Contains("<span class=\"muted-dash\">no model-call data</span>", html);   // the cell
        Assert.DoesNotContain("no trace<", html);
        Assert.DoesNotContain("(no trace)", html);
        Assert.DoesNotContain("With a trace", html);
        Assert.Contains("Only turns with model-call data are counted.", html);   // the note under the model profile
        Assert.DoesNotContain("Only turns with a trace", html);
    }

    [Fact]
    public void ModelCallShare_IsTheShareOfTheTurnInsideItsRecordedModelCalls_NullWhenUnknown_CappedAtOne()
    {
        Assert.Equal(0.25, TurnDashboard.ModelCallShare(Turn("1", "a", duration: 8000, steps:
        [
            Call(0, "model-a", 0, 1000),
            new AssistantTurnStep { Ordinal = 1, Kind = TurnStepKind.ExecuteTool, Name = "tool", StartedAt = T0, DurationMs = 6000 },     // a tool is not a model call
            Call(2, "model-a", 7000, 1000),
        ])));
        Assert.Equal(1.0, TurnDashboard.ModelCallShare(Turn("2", "a", duration: 1000, steps: [Call(0, "model-a", 0, 800), Call(1, "model-a", 0, 800)])));   // overlapping calls cap at all of it
        Assert.Null(TurnDashboard.ModelCallShare(Turn("3", "a")));                                   // no trace
        Assert.Null(TurnDashboard.ModelCallShare(Turn("4", "a", duration: 0, steps: [Call(0, "model-a", 0, 10)])));   // no length
    }

    [Fact]
    public void TheDashboard_ShowsTheMedianTimeInsideRecordedCalls_AndExplainsTheTwoRecordsOfTheModel()
    {
        var html = TurnReportRenderer.Render(Data(
            Turn("t-1", "a", duration: 10000, steps: [Call(0, "model-a", 0, 2000)]),
            Turn("t-2", "a", duration: 10000, steps: [Call(0, "model-a", 0, 6000)]),
            Turn("t-3", "a", duration: 10000, steps: [Call(0, "model-a", 0, 9000)])));

        Assert.Contains("Time inside recorded model calls (median)", html);
        Assert.Contains("<div class=\"kpi-value tabular\">60%</div>", html);
        Assert.Contains("Two records of the model.", html);
        Assert.Contains("neither can be taken as the model that wrote the answer", html);
        Assert.DoesNotContain("better guide", html);
        Assert.Contains("It is an estimate, not proof.", html);
    }

    [Fact]
    public void TheTurnRow_ShowsWhenTheTraceSaysItStarted_AndTheShareInModelCalls_OnlyWhenKnown()
    {
        var html = TurnReportRenderer.Render(Data(Turn("t-1", "a", day: 0, duration: 100000, steps: [Call(0, "model-a", 0, 33000)])));

        // The helper builds OccurredAt = start of the day and StartedAt = the same instant: nothing to say about a start time.
        Assert.DoesNotContain(">started ", html);
        Assert.Contains("33% in model calls", html);

        var ended = new AssistantTurn
        {
            TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = "t-2", AppId = "app-1", OccurredAt = T0.AddSeconds(102), StartedAt = T0, UserId = "ann@example.test",
            Traced = true, DurationMs = 102000, CallCount = 1, Steps = [Call(0, "model-a", 0, 5000)],
        };
        var html2 = TurnReportRenderer.Render(Data(ended));

        Assert.Contains(">started 10:00:00</span>", html2);          // it ended at 10:01:42 (the logged time), and started at 10:00:00
        Assert.Contains("10:01:42", html2);
        Assert.Contains("5% in model calls", html2);
        Assert.DoesNotContain("in model calls", TurnReportRenderer.Render(Data(Turn("t-3", "a"))));   // no trace, no share
    }

    [Fact]
    public void TheColumnsAndFilters_NameTheTwoRecords_WithHoverText_AndTheOldWordingIsGone()
    {
        var html = TurnReportRenderer.Render(Data(Turn("t-1", "model-a", steps: [Call(0, "model-b", 0, 10)])));

        Assert.Contains(">Audit-log model</th>", html);
        Assert.Contains(">Models in recorded calls</th>", html);
        Assert.Contains("title=\"The model field of the vendor's audit log entry", html);
        Assert.Contains("<label>Model in recorded calls<select id=\"f-model\">", html);
        Assert.Contains("Only turns whose recorded calls used a different model than the audit log", html);
        Assert.DoesNotContain(">Logged model<", html);
        Assert.DoesNotContain(">Models that ran<", html);
        Assert.DoesNotContain("ran a different model than logged", html);
        Assert.DoesNotContain("Each model that ran", html);
    }

    [Fact]
    public void TheTimelineHeader_SaysHowMuchOfTheTurnTheRecordedCallsCover()
    {
        Assert.Contains("Recorded model calls cover ", TurnReportAssets.Script);
        Assert.Contains("the rest is time inside no recorded model call", TurnReportAssets.Script);
    }

    [Fact]
    public void AReportWithNoTurns_HasNoDashboard_NoFilterBar_AndNoScript()
    {
        var html = TurnReportRenderer.Render(Data());

        Assert.DoesNotContain("id=\"dashboard\"", html);
        Assert.DoesNotContain("filter-bar\" role", html);
        Assert.DoesNotContain("<script", html);
        Assert.Contains("No turns are stored for this window.", html);
    }

    [Fact]
    public void TheReportsScript_IsInline_MakesNoNetworkCall_StoresNothing_AndNeverBuildsMarkupFromData()
    {
        var script = TurnReportAssets.Script;

        foreach (var forbidden in new[] { "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(", "new Function", "fetch(", "XMLHttpRequest", "WebSocket", "sendBeacon", "localStorage", "sessionStorage", "document.cookie", "http://", "https://", "import(" })
        {
            Assert.DoesNotContain(forbidden, script);
        }

        var html = TurnReportRenderer.Render(Data(Turn("t-1", "a", steps: [Call(0, "model-a", 0, 1)])));
        Assert.DoesNotContain("<script src", html);
        Assert.DoesNotContain("<link ", html);
        Assert.Equal(1, CountOf(html, "<script"));
        Assert.DoesNotContain("src=\"http", html);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}

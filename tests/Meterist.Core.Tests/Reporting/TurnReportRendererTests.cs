using Meterist.Core.Models;
using Meterist.Core.Reporting;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Reporting;

public class TurnReportRendererTests
{
    private const string PromptSentinel = "SENTINEL-PROMPT-DO-NOT-LEAK";
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AssistantTurnStep Call(int ordinal, string model, long input, long output) =>
        new() { Ordinal = ordinal, Kind = TurnStepKind.GenerateContent, Name = model, InputTokens = input, OutputTokens = output };

    private static AssistantTurn Turn(
        string trace = "trace-1", string? prompt = "synthetic prompt", bool traced = true, string? label = "run-1", int minute = 0,
        params AssistantTurnStep[] steps) => TurnBy("ann@example.test", trace, prompt, traced, label, minute, steps);

    private static AssistantTurn TurnBy(
        string user, string trace = "trace-1", string? prompt = "synthetic prompt", bool traced = true, string? label = "run-1", int minute = 0,
        params AssistantTurnStep[] steps) => new()
    {
        TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = trace, AppId = "app-1", OccurredAt = T0.AddMinutes(minute),
        UserId = user, SelectionMode = TurnSelectionMode.Auto, AuditModel = "model-logged", AnswerState = "SUCCEEDED",
        RunLabel = label, PromptText = prompt, DurationMs = traced ? 9500 : null, Traced = traced, CallCount = steps.Count(s => s.Kind == TurnStepKind.GenerateContent),
        InputTokens = steps.Sum(s => s.InputTokens ?? 0), OutputTokens = steps.Sum(s => s.OutputTokens ?? 0), Steps = [.. steps],
    };

    private static TurnReportData Data(IReadOnlyList<AssistantTurn> turns, bool prompts = true, Func<AssistantTurn, string?>? trace = null, Func<AssistantTurn, string?>? log = null) => new()
    {
        TenantId = "t1", VendorName = "Gemini Enterprise", Since = T0, Until = T0.AddDays(1), Turns = turns, GeneratedAt = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc),
        IncludePrompts = prompts, TraceLink = trace, LogLink = log,
    };

    [Fact]
    public void Render_IsAWholeDocument_WithABannerSayingItHoldsPeopleAndPrompts_AndEverythingInUtc()
    {
        var html = TurnReportRenderer.Render(Data([Turn(steps: [Call(0, "model-a", 1200, 80)])]));

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<meta charset=\"utf-8\">", html);
        Assert.Contains("This report holds user identities and the prompt text of the turns below.", html);
        Assert.Contains("Responses are never stored by Meterist", html);
        Assert.Contains("2026-12-01 10:00 to 2026-12-02 10:00 UTC", html);
        Assert.Contains("All times are UTC.", html);
        Assert.EndsWith("</html>\n", html);
    }

    [Fact]
    public void Render_ShowsEachTurnWithItsModelChainTokensAndPrompt()
    {
        var html = TurnReportRenderer.Render(Data(
            [Turn(steps: [Call(1, "model-b", 2000, 300), Call(0, "model-a", 1200, 80)])]));

        Assert.Contains("ann@example.test", html);
        Assert.Contains("model-logged", html);
        Assert.Contains("<div class=\"call\">model-a <span class=\"muted-dash\">(1,200/80)</span></div><div class=\"call\">model-b <span class=\"muted-dash\">(2,000/300)</span></div>", html);   // one call to a line, in step order
        Assert.Contains("3,200 / 380", html);
        Assert.Contains(">9.5<", html);
        Assert.Contains("SUCCEEDED", html);
        Assert.Contains("run-1", html);
        Assert.Contains("<div class=\"prompt\">synthetic prompt</div>", html);
    }

    [Fact]
    public void Render_AnUntracedTurn_SaysNoTrace_NotZeroTokens()
    {
        var html = TurnReportRenderer.Render(Data([Turn(traced: false)]));

        Assert.Contains("no model-call data", html);
        Assert.DoesNotContain("0 / 0", html);
    }

    [Fact]
    public void Render_OtherStepsAreListedUnderTheChain()
    {
        var tool = new AssistantTurnStep { Ordinal = 1, Kind = TurnStepKind.ExecuteTool, Name = "execute_tool lookup" };
        var html = TurnReportRenderer.Render(Data([Turn(steps: [Call(0, "model-a", 1, 1), tool])]));

        Assert.Contains("<details><summary>1 other step(s)</summary>ExecuteTool: execute_tool lookup</details>", html);
    }

    [Fact]
    public void Render_APromptIsHtmlEncoded_SoItCannotInjectMarkupOrScript()
    {
        var hostile = "<script>alert('x')</script><img src=x onerror=alert(1)> & \"quotes\"";

        var html = TurnReportRenderer.Render(Data([Turn(prompt: hostile)]));

        Assert.DoesNotContain("<script>alert", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img src=x", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(&#39;x&#39;)&lt;/script&gt;", html);
        Assert.Contains("&amp; &quot;quotes&quot;", html);
    }

    [Fact]
    public void Render_EveryOtherFieldIsEncodedToo()
    {
        var turn = Turn();
        var hostile = new AssistantTurn
        {
            TenantId = turn.TenantId, VendorId = turn.VendorId, TraceId = "t", AppId = "a", OccurredAt = T0, UserId = "<u>x</u>",
            AuditModel = "<m>", RequestedModel = "<r>", AnswerState = "<s>", RunLabel = "<l>", Traced = true, Steps = [Call(0, "<call>", 1, 1)],
        };
        var data = new TurnReportData
        {
            TenantId = "<tenant>", VendorName = "<vendor>", Since = T0, Until = T0.AddHours(1), Turns = [hostile], GeneratedAt = T0, FilterDescription = "<filter>",
        };

        var html = TurnReportRenderer.Render(data);

        foreach (var raw in new[] { "<u>", "<m>", "<r>", "<s>", "<l>", "<call>", "<tenant>", "<vendor>", "<filter>" })
        {
            Assert.DoesNotContain(raw, html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Render_WithoutPrompts_ShowsNoPromptTextAnywhere_AndTheBannerDoesNotClaimPrompts()
    {
        var html = TurnReportRenderer.Render(Data([Turn(prompt: PromptSentinel)], prompts: false));

        Assert.DoesNotContain(PromptSentinel, html, StringComparison.Ordinal);
        Assert.Contains("hidden", html);
        Assert.Contains("This report holds user identities.", html);
        Assert.DoesNotContain("and the prompt text", html);
    }

    [Fact]
    public void Render_ATurnWithNoStoredPrompt_SaysNotStored()
    {
        var html = TurnReportRenderer.Render(Data([Turn(prompt: null)]));

        Assert.Contains("not stored", html);
    }

    [Fact]
    public void Render_LinksAreRenderedOnlyForGoogleCloudConsoleAddresses()
    {
        var turns = new[] { Turn("a"), Turn("b"), Turn("c") };

        string? Trace(AssistantTurn t) => t.TraceId switch
        {
            "a" => "https://console.cloud.google.com/traces/explorer;traceId=a?project=p",
            "b" => "javascript:alert(1)",
            _ => "https://evil.example/phish",
        };

        var html = TurnReportRenderer.Render(Data(turns, trace: Trace, log: t => t.TraceId == "a" ? "https://console.cloud.google.com/logs/query;query=x?project=p" : null));

        Assert.Contains("<a href=\"https://console.cloud.google.com/traces/explorer;traceId=a?project=p\" target=\"_blank\" rel=\"noopener noreferrer\">trace</a>", html);
        Assert.Contains(">log entry</a>", html);
        Assert.DoesNotContain("javascript:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("evil.example", html, StringComparison.Ordinal);
        Assert.Equal(1, html.Split(">trace</a>").Length - 1);
    }

    [Fact]
    public void Render_ALinkWithAQuoteInIt_CannotBreakOutOfTheAttribute()
    {
        var html = TurnReportRenderer.Render(Data([Turn()], trace: _ => "https://console.cloud.google.com/x\" onmouseover=\"alert(1)"));

        Assert.DoesNotContain("onmouseover", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_TheSummaryAndRunLabelsAreShown_AndTurnsAreOldestFirst()
    {
        var html = TurnReportRenderer.Render(Data(
        [
            Turn("late", label: null, minute: 30, steps: [Call(0, "model-b", 1, 1)]),
            Turn("early", label: "run-1", minute: 0, steps: [Call(0, "model-a", 1, 1)]),
        ]));

        Assert.Contains("Which models answered", html);
        Assert.Contains("Run labels", html);
        Assert.Contains("<i>no label</i>", html);
        var turnsSection = html[html.IndexOf("Each prompt and the models that answered it", StringComparison.Ordinal)..];
        Assert.True(turnsSection.IndexOf("10:00:00", StringComparison.Ordinal) < turnsSection.IndexOf("10:30:00", StringComparison.Ordinal));
    }

    [Fact]
    public void Render_GroupsByUser_ThenByDay_OldestFirstWithinTheDay()
    {
        var html = TurnReportRenderer.Render(Data(
        [
            TurnBy("zed@example.test", "z1", minute: 5),
            TurnBy("ann@example.test", "a-day2", minute: 24 * 60 + 5),
            TurnBy("ann@example.test", "a-late", minute: 90),
            TurnBy("ann@example.test", "a-early", minute: 30),
        ]));

        var turns = html[html.IndexOf("Each prompt and the models that answered it", StringComparison.Ordinal)..];
        var order = new[]
        {
            turns.IndexOf("id=\"user-1\"", StringComparison.Ordinal),
            turns.IndexOf("2026-12-01 &mdash; <span class=\"d-count\">2</span> turn(s)", StringComparison.Ordinal),
            turns.IndexOf("10:30:00", StringComparison.Ordinal),
            turns.IndexOf("11:30:00", StringComparison.Ordinal),
            turns.IndexOf("2026-12-02 &mdash; <span class=\"d-count\">1</span> turn(s)", StringComparison.Ordinal),
            turns.IndexOf("id=\"user-2\"", StringComparison.Ordinal),
        };
        Assert.All(order, i => Assert.True(i >= 0));
        Assert.Equal(order.OrderBy(i => i), order);
        Assert.Contains("ann@example.test</b> &mdash; <span class=\"g-stats\">3 turn(s) on 2 day(s)", turns);
        Assert.Contains("zed@example.test</b> &mdash; <span class=\"g-stats\">1 turn(s) on 1 day(s)", turns);
        Assert.DoesNotContain("<th>User</th>\n              <th>Mode</th>", turns);   // the user is the group, not a column
    }

    [Fact]
    public void Render_HasAUserIndexWithLinksToEachGroup()
    {
        var html = TurnReportRenderer.Render(Data([TurnBy("ann@example.test", "a1"), TurnBy("bob@example.test", "b1", minute: 10)]));

        Assert.Contains("<a href=\"#user-1\">ann@example.test</a>", html);
        Assert.Contains("<a href=\"#user-2\">bob@example.test</a>", html);
        Assert.Contains("id=\"user-1\"", html);
        Assert.Contains("id=\"user-2\"", html);
    }

    [Fact]
    public void Render_AUserWithNoName_IsGroupedAsUnknown_AndComesLast_AndUsersAreEncoded()
    {
        var html = TurnReportRenderer.Render(Data([TurnBy("", "x1"), TurnBy("<b>mallory</b>@example.test", "m1"), TurnBy("ann@example.test", "a1")]));

        var unknown = html.LastIndexOf("(unknown)</b>", StringComparison.Ordinal);
        Assert.True(unknown > html.IndexOf("ann@example.test</b>", StringComparison.Ordinal));
        Assert.True(unknown > html.IndexOf("&lt;b&gt;mallory", StringComparison.Ordinal));
        Assert.DoesNotContain("<b>mallory</b>", html);
    }

    [Fact]
    public void Render_AUsersTurnsOnTheSameUtcDay_StayTogether_AcrossMidnightBoundaries()
    {
        var html = TurnReportRenderer.Render(Data(
        [
            TurnBy("ann@example.test", "a1", minute: 13 * 60 + 59),   // 23:59 on the 1st
            TurnBy("ann@example.test", "a2", minute: 14 * 60),        // 00:00 on the 2nd
        ]));

        Assert.Contains("2026-12-01 &mdash; <span class=\"d-count\">1</span> turn(s)", html);
        Assert.Contains("2026-12-02 &mdash; <span class=\"d-count\">1</span> turn(s)", html);
    }

    [Fact]
    public void Render_ALargeReport_StartsTheGroupsCollapsed_ASmallOneOpen()
    {
        var small = TurnReportRenderer.Render(Data([Turn()]));
        var large = TurnReportRenderer.Render(Data(Enumerable.Range(0, 501).Select(i => Turn($"t{i}", minute: i)).ToList()));

        Assert.Contains("id=\"user-1\" data-user=\"ann@example.test\" open>", small);
        Assert.DoesNotContain("data-user=\"ann@example.test\" open>", large);
        Assert.Contains("id=\"user-1\" data-user=\"ann@example.test\">", large);
    }

    [Fact]
    public void Render_WhenNoTurnHasAPrompt_ExplainsWhy_ButNotWhenSomeDo_OrPromptsAreHidden()
    {
        Assert.Contains("PromptCapture", TurnReportRenderer.Render(Data([Turn(prompt: null)])));
        Assert.DoesNotContain("No prompt text is stored", TurnReportRenderer.Render(Data([Turn(prompt: null), Turn("t2", prompt: "synthetic prompt")])));
        Assert.DoesNotContain("No prompt text is stored", TurnReportRenderer.Render(Data([Turn(prompt: null)], prompts: false)));
    }

    [Fact]
    public void Render_NoTurns_SaysSo_AndStillHasTheBanner()
    {
        var html = TurnReportRenderer.Render(Data([]));

        Assert.Contains("No turns are stored for this window.", html);
        Assert.Contains("privacy-banner", html);
    }

    [Fact]
    public void Render_TheFilterDescription_IsShownInTheHeader()
    {
        var data = new TurnReportData
        {
            TenantId = "t1", VendorName = "Gemini Enterprise", Since = T0, Until = T0.AddDays(1), Turns = [], GeneratedAt = T0, FilterDescription = "Run label: run-1",
        };

        Assert.Contains("Run label: run-1", TurnReportRenderer.Render(data));
    }

    [Theory]
    [InlineData("https://console.cloud.google.com@evil.example/x")]        // user-info trick
    [InlineData("https://console.cloud.google.com.evil.example/x")]        // look-alike host
    [InlineData("http://console.cloud.google.com/x")]                      // not https
    [InlineData("https://console.cloud.google.com/x y")]                   // whitespace
    [InlineData("https://console.cloud.google.com/x\ny")]                  // newline
    [InlineData("//console.cloud.google.com/x")]
    [InlineData("HTTPS://console.cloud.google.com/x")]
    public void Render_ALookAlikeOrMalformedLink_IsNeverRendered(string url)
    {
        var html = TurnReportRenderer.Render(Data([Turn()], trace: _ => url, log: _ => url));

        Assert.DoesNotContain("target=\"_blank\"", html, StringComparison.Ordinal);   // the only links out; the user index links are in-page (#user-N)
        Assert.DoesNotContain("evil.example", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_ACallWithNoTokenCounts_ShowsTheModelWithoutAFigure()
    {
        var call = new AssistantTurnStep { Ordinal = 0, Kind = TurnStepKind.GenerateContent, Name = "model-a" };
        var html = TurnReportRenderer.Render(Data([Turn(steps: [call])]));

        Assert.Contains("model-a", html);
        Assert.DoesNotContain("model-a <span class=\"muted-dash\">(", html);
    }
}

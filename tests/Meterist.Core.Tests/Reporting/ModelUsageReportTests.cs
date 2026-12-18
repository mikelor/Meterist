using Meterist.Core.Models;
using Meterist.Core.Reporting;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Reporting;

/// <summary>The text-free model-usage summary and its opt-in section of the standard (client-facing) report.</summary>
public class ModelUsageReportTests
{
    private const string PromptSentinel = "SENTINEL-PROMPT-DO-NOT-LEAK";
    private const string UserSentinel = "sentinel-user@example.test";

    private static readonly DateOnly Anchor = new(2026, 12, 1);
    private static readonly DateRange Period = new(Anchor, new DateOnly(2026, 12, 14));
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AssistantTurnStep Call(int ordinal, string model, long input, long output) =>
        new() { Ordinal = ordinal, Kind = TurnStepKind.GenerateContent, Name = model, InputTokens = input, OutputTokens = output };

    private static AssistantTurn Turn(
        string trace, TurnSelectionMode mode, string? logged, bool traced = true, params AssistantTurnStep[] steps) => new()
    {
        TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = trace, AppId = "app-1", OccurredAt = T0, UserId = UserSentinel,
        UserEmail = UserSentinel, SelectionMode = mode, AuditModel = logged, PromptText = PromptSentinel, Traced = traced, Steps = [.. steps],
        CallCount = steps.Length, InputTokens = steps.Sum(s => s.InputTokens ?? 0), OutputTokens = steps.Sum(s => s.OutputTokens ?? 0),
    };

    private static List<AssistantTurn> Sample() =>
    [
        Turn("a", TurnSelectionMode.Auto, "model-lite", steps: [Call(0, "model-lite", 100, 10)]),
        Turn("b", TurnSelectionMode.Auto, "model-pro", steps: [Call(0, "model-lite", 200, 20), Call(1, "model-pro", 300, 30)]),
        Turn("c", TurnSelectionMode.Auto, "model-pro", steps: [Call(0, "model-other", 50, 5)]),    // the log and the spans disagree
        Turn("d", TurnSelectionMode.Explicit, "model-pro", steps: [Call(0, "model-pro", 10, 1)]),
        Turn("e", TurnSelectionMode.Auto, null, traced: false),
        Turn("f", TurnSelectionMode.Unknown, "  ", traced: false),
    ];

    [Fact]
    public void Summarize_CountsTurnsByModeAndLoggedModel_AndModelsThatRan()
    {
        var summary = ModelUsageSummarizer.Summarize("t1", Sample());

        Assert.Equal(("t1", 6, 2), (summary.TenantId, summary.TurnCount, summary.UntracedTurns));
        Assert.Equal(4, summary.TurnsByMode[TurnSelectionMode.Auto]);
        Assert.Equal(1, summary.TurnsByMode[TurnSelectionMode.Explicit]);
        Assert.Equal(1, summary.TurnsByMode[TurnSelectionMode.Unknown]);

        Assert.Contains(new ModelUsageByLoggedModel(TurnSelectionMode.Auto, "model-pro", 2), summary.ByLoggedModel);
        Assert.Contains(new ModelUsageByLoggedModel(TurnSelectionMode.Auto, "model-lite", 1), summary.ByLoggedModel);
        Assert.Contains(new ModelUsageByLoggedModel(TurnSelectionMode.Explicit, "model-pro", 1), summary.ByLoggedModel);
        Assert.Contains(new ModelUsageByLoggedModel(TurnSelectionMode.Auto, ModelUsageSummarizer.NoModel, 1), summary.ByLoggedModel);
        Assert.Contains(new ModelUsageByLoggedModel(TurnSelectionMode.Unknown, ModelUsageSummarizer.NoModel, 1), summary.ByLoggedModel);

        // Models that ran: only traced turns, most calls first (a tie falls back to the model name).
        Assert.Equal(["model-lite", "model-pro", "model-other"], summary.ByRanModel.Select(r => r.Model));
        var lite = summary.ByRanModel.Single(r => r.Model == "model-lite");
        Assert.Equal((2, 2L, 300L, 30L), (lite.Turns, lite.Calls, lite.InputTokens, lite.OutputTokens));
        var pro = summary.ByRanModel.Single(r => r.Model == "model-pro");
        Assert.Equal((2, 2L, 310L, 31L), (pro.Turns, pro.Calls, pro.InputTokens, pro.OutputTokens));

        Assert.Equal(1, summary.TurnsWithSeveralModels);   // "b"
        Assert.Equal(1, summary.LoggedModelNotAmongRan);   // "c": logged model-pro, ran model-other
    }

    [Fact]
    public void Summarize_NoTurns_IsAnEmptySummary()
    {
        var summary = ModelUsageSummarizer.Summarize("t1", []);

        Assert.Equal(0, summary.TurnCount);
        Assert.Empty(summary.ByLoggedModel);
        Assert.Empty(summary.ByRanModel);
    }

    [Fact]
    public void TheSummary_HoldsNoPromptNoUserAndNoTraceId()
    {
        var summary = ModelUsageSummarizer.Summarize("t1", Sample());

        var everything = string.Join(
            "|",
            summary.TurnsByMode.Select(kv => $"{kv.Key}={kv.Value}")
                .Concat(summary.ByLoggedModel.Select(r => $"{r.Mode}/{r.Model}/{r.Turns}"))
                .Concat(summary.ByRanModel.Select(r => $"{r.Model}/{r.Turns}/{r.Calls}/{r.InputTokens}/{r.OutputTokens}")));

        Assert.DoesNotContain(PromptSentinel, everything, StringComparison.Ordinal);
        Assert.DoesNotContain(UserSentinel, everything, StringComparison.Ordinal);
        Assert.DoesNotContain(PromptSentinel, summary.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    // ---- the opt-in section of the standard report

    private static ReportData Report(IReadOnlyList<ModelUsageSummary>? usage = null) => new()
    {
        Period = Period,
        WeekAnchor = Anchor,
        Tenants =
        [
            new TenantReportData
            {
                TenantId = "t1",
                Vendors = VendorCatalog.All
                    .Select(v => new VendorReportData { Vendor = v, Weeks = [], CurrentRates = [], SourceDayCounts = new Dictionary<string, int>() })
                    .ToList(),
            },
        ],
        GeneratedAt = new DateTime(2026, 12, 15, 12, 0, 0),
        ModelUsage = usage,
    };

    [Fact]
    public void TheStandardReport_OmitsTheSectionByDefault()
    {
        var html = ClientBenchmarkReportRenderer.Render(Report());

        Assert.DoesNotContain("Model usage", html, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStandardReport_WithTheOptIn_ShowsCountsOnly_NeverAPromptOrAPerson()
    {
        var html = ClientBenchmarkReportRenderer.Render(Report([ModelUsageSummarizer.Summarize("t1", Sample())]));

        var section = html[html.IndexOf("<h2>Model usage</h2>", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("</section>", StringComparison.Ordinal)];
        Assert.Contains("Auto (the engine chose)", section);
        Assert.Contains("Explicit (the person chose)", section);
        Assert.Contains("model-lite", section);
        Assert.Contains("model-pro", section);
        Assert.Contains("evaluation data, not billing", section);
        Assert.DoesNotContain(PromptSentinel, html, StringComparison.Ordinal);
        Assert.DoesNotContain(UserSentinel, html, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSection_SaysHowManyTurnsHadNoTrace_AndHowOftenTheLogAndTheSpansDisagreed()
    {
        var html = ClientBenchmarkReportRenderer.Render(Report([ModelUsageSummarizer.Summarize("t1", Sample())]));

        Assert.Contains("4 of 6 turn(s) had model-call data; the other 2 have unknown calls and tokens", html);
        Assert.Contains("1 traced turn(s) called more than one model, and in 1 the model the log recorded was not one that ran", html);
    }

    [Fact]
    public void TheSection_EncodesModelNamesAndTenantIds()
    {
        var turns = new List<AssistantTurn> { Turn("a", TurnSelectionMode.Auto, "<script>alert(1)</script>", steps: [Call(0, "<img src=x>", 1, 1)]) };

        var html = ClientBenchmarkReportRenderer.Render(Report([ModelUsageSummarizer.Summarize("<b>t1</b>", turns)]));

        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img src=x>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>t1</b>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void TheSection_ForATenantWithNoTurns_SaysNoneAreStored()
    {
        var html = ClientBenchmarkReportRenderer.Render(Report([ModelUsageSummarizer.Summarize("t1", [])]));

        Assert.Contains("No turns are stored for this period.", html);
    }

    [Fact]
    public void TheManifest_IsIdentical_WithOrWithoutModelUsage()
    {
        var without = new ReportData
        {
            Period = Period, WeekAnchor = Anchor, Aggregation = AggregationPeriod.Month, Tenants = Report().Tenants, GeneratedAt = new DateTime(2026, 12, 15, 12, 0, 0),
        };
        var with = without.WithModelUsage([ModelUsageSummarizer.Summarize("t1", Sample())]);

        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(ReportManifest.From(without)),
            System.Text.Json.JsonSerializer.Serialize(ReportManifest.From(with)));
        Assert.Null(without.ModelUsage);
        Assert.Single(with.ModelUsage!);
        Assert.Equal(without.Period, with.Period);
        Assert.Equal(without.GeneratedAt, with.GeneratedAt);
        Assert.Equal(AggregationPeriod.Month, with.Aggregation);   // a non-default value survives the copy
        Assert.Same(without.Tenants, with.Tenants);
        Assert.Equal(without.WeekAnchor, with.WeekAnchor);
    }
}

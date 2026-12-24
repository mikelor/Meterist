using Meterist.Core.Vendors;
using Meterist.Vendors.ClaudeEnterprise;
using Meterist.Vendors.Tests.GeminiEnterprise;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meterist.Vendors.Tests.ClaudeEnterprise;

public class ClaudeEnterpriseSpendExtractorTests
{
    private static readonly DateRange Period = new(new DateOnly(2026, 7, 19), new DateOnly(2026, 7, 25));

    [Fact]
    public async Task ExtractAsync_WithConfiguredCredential_GroupsRowsByRecordDate()
    {
        const string analyticsApiKey = "sk-ant-fake-analytics-key";

        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, analyticsApiKey, TestContext.Current.CancellationToken);

        var day1 = new DateOnly(2026, 7, 20);
        var day2 = new DateOnly(2026, 7, 21);
        var rows = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?>
            {
                [ClaudeAnalyticsCostRowFields.RecordDate] = day1,
                [ClaudeAnalyticsCostRowFields.AmountUsd] = 5.00m,
            },
            new Dictionary<string, object?>
            {
                [ClaudeAnalyticsCostRowFields.RecordDate] = day1,
                [ClaudeAnalyticsCostRowFields.AmountUsd] = 2.00m,
            },
            new Dictionary<string, object?>
            {
                [ClaudeAnalyticsCostRowFields.RecordDate] = day2,
                [ClaudeAnalyticsCostRowFields.AmountUsd] = 9.00m,
            },
        };
        var repository = new FakeClaudeAnalyticsCostReportRepository(rows);

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, repository, NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        Assert.Equal(VendorCatalog.ClaudeEnterprise.Id, result.VendorId);
        Assert.Equal("ecosync", result.TenantId);
        Assert.Equal(Period, result.Period);

        // Every day in the 7-day period (Jul 19-25) must be present, not just
        // the 2 days with actual activity — a zero-activity day must still
        // reach the normalizer so its SeatFee accrues.
        Assert.Equal(7, result.RecordsByDate.Count);
        Assert.Equal(2, result.RecordsByDate[day1].Count);
        Assert.Single(result.RecordsByDate[day2]);
        Assert.Empty(result.RecordsByDate[new DateOnly(2026, 7, 19)]);
        Assert.Empty(result.RecordsByDate[new DateOnly(2026, 7, 22)]);

        Assert.Equal(analyticsApiKey, repository.ReceivedAnalyticsApiKey);
        Assert.Equal(Period, repository.ReceivedPeriod);
    }

    [Fact]
    public async Task ExtractAsync_PassesTheCoveredDaysAndNotesFromThePullThrough()
    {
        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, "sk-ant-fake-analytics-key", TestContext.Current.CancellationToken);
        var covered = new[] { new DateOnly(2026, 7, 19), new DateOnly(2026, 7, 20) };
        var repository = new FakeClaudeAnalyticsCostReportRepository { CoveredDays = covered, Notes = ["refreshed note"] };

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, repository, NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        Assert.Equal(covered, result.CoveredDays);
        Assert.Equal(["refreshed note"], result.Notes);
        // The daily zero-fill is unchanged by coverage: every day of the period still has a key.
        Assert.Equal(7, result.RecordsByDate.Count);
    }

    [Fact]
    public async Task ExtractAsync_LeavesADayWithAnUnreadableCostRowOutEntirely_RowsAndGapFillAlike()
    {
        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, "sk-ant-fake-analytics-key", TestContext.Current.CancellationToken);
        var held = new DateOnly(2026, 7, 21);
        var fine = new DateOnly(2026, 7, 22);
        IReadOnlyDictionary<string, object?> Row(DateOnly day, decimal dollars) => new Dictionary<string, object?>
        {
            [ClaudeAnalyticsCostRowFields.RecordDate] = day,
            [ClaudeAnalyticsCostRowFields.AmountUsd] = dollars,
        };

        // The held day came back as a zero-dollar row (the amount was missing) beside a real one; the other day is fine.
        var repository = new FakeClaudeAnalyticsCostReportRepository([Row(held, 0m), Row(held, 3m), Row(fine, 5m)])
        {
            UnreliableDays = [held],
        };

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, repository, NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        // Claude's daily records are overwritten on every pull, so a short or empty held day would replace a real stored
        // total with less. It gets no key at all: not its rows, and not the empty-day fill-in a quiet day gets.
        Assert.DoesNotContain(held, result.RecordsByDate.Keys);
        Assert.Equal([held], result.HeldBackDays);   // reported, so the run can say so instead of looking clean
        Assert.Equal(6, result.RecordsByDate.Count);
        Assert.Single(result.RecordsByDate[fine]);
        // Every other day still has its key, so a quiet day still accrues its seat fee.
        Assert.Empty(result.RecordsByDate[new DateOnly(2026, 7, 19)]);
    }

    [Fact]
    public async Task ExtractAsync_WhenTheWholeWindowIsUnreliable_WritesNothingForAnyDayOfIt()
    {
        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, "sk-ant-fake-analytics-key", TestContext.Current.CancellationToken);
        // A row whose day cannot be read taints every day in its window, including days with no rows at all.
        var repository = new FakeClaudeAnalyticsCostReportRepository { UnreliableDays = Period.EnumerateDays().ToList() };

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, repository, NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        Assert.Empty(result.RecordsByDate);
        Assert.Equal(Period.EnumerateDays(), result.HeldBackDays.Order());
    }

    [Fact]
    public async Task ExtractAsync_WhenNothingIsUnreliable_ReportsNoHeldBackDays()
    {
        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, "sk-ant-fake-analytics-key", TestContext.Current.CancellationToken);

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, new FakeClaudeAnalyticsCostReportRepository(), NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        Assert.Empty(result.HeldBackDays);
    }

    [Fact]
    public async Task ExtractAsync_DoesNotFillInDaysBeforeWhereThePullActuallyStarted()
    {
        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, "sk-ant-fake-analytics-key", TestContext.Current.CancellationToken);

        // The API could not be asked about the first three days of the period (7 days, Jul 19-25), so they were never read.
        var effectiveStart = Period.Start.AddDays(3);
        var rowOnAskedDay = new Dictionary<string, object?>
        {
            [ClaudeAnalyticsCostRowFields.RecordDate] = effectiveStart.AddDays(1),
            [ClaudeAnalyticsCostRowFields.AmountUsd] = 4.00m,
        };
        var repository = new FakeClaudeAnalyticsCostReportRepository([rowOnAskedDay]) { EffectiveStart = effectiveStart };

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, repository, NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        // No key at all for the days before it, so they never reach the normalizer or the upsert: an empty day would be stored
        // as $0 over a real total. Every day from the start on still has a key, so a quiet day still accrues its seat fee.
        Assert.Equal(Period.EnumerateDays().Where(d => d >= effectiveStart), result.RecordsByDate.Keys.Order());
        Assert.DoesNotContain(result.RecordsByDate.Keys, d => d < effectiveStart);
        Assert.Equal(4, result.RecordsByDate.Count);
        Assert.Equal(Period, result.Period);
    }

    [Fact]
    public async Task ExtractAsync_APeriodEntirelyBeforeTheStart_FillsInNothing()
    {
        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, "sk-ant-fake-analytics-key", TestContext.Current.CancellationToken);
        var repository = new FakeClaudeAnalyticsCostReportRepository { EffectiveStart = Period.End.AddDays(1) };

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, repository, NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        Assert.Empty(result.RecordsByDate);
    }

    [Fact]
    public async Task ExtractAsync_WhenThePullStartedAtThePeriodStart_FillsInEveryDay()
    {
        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, "sk-ant-fake-analytics-key", TestContext.Current.CancellationToken);
        var repository = new FakeClaudeAnalyticsCostReportRepository { EffectiveStart = Period.Start };

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, repository, NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        Assert.Equal(7, result.RecordsByDate.Count);
    }

    [Fact]
    public async Task ExtractAsync_FromASourceThatCannotSayWhatIsComplete_ReportsNoCoveredDays()
    {
        var secretStore = new FakeSecretStore();
        await secretStore.SetCredentialAsync(
            "ecosync", VendorCatalog.ClaudeEnterprise.Id, "sk-ant-fake-analytics-key", TestContext.Current.CancellationToken);

        var extractor = new ClaudeEnterpriseSpendExtractor(
            secretStore, new RowsOnlyClaudeCostRepository(), NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);
        var result = await extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken);

        // Null selects the plain upsert path in the extraction service, so nothing stored is ever removed.
        Assert.Null(result.CoveredDays);
        Assert.Empty(result.Notes);
        Assert.Equal(7, result.RecordsByDate.Count);
    }

    [Fact]
    public async Task ExtractAsync_WithNoCredentialConfigured_ThrowsInvalidOperation()
    {
        var extractor = new ClaudeEnterpriseSpendExtractor(
            new FakeSecretStore(), new FakeClaudeAnalyticsCostReportRepository([]),
            NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => extractor.ExtractAsync("ecosync", Period, TestContext.Current.CancellationToken));
        Assert.Contains("ecosync", ex.Message);
    }
}

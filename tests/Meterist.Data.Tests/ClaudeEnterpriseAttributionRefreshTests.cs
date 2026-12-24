using Meterist.Core.Extraction;
using Meterist.Core.Models;
using Meterist.Core.Persistence;
using Meterist.Core.Secrets;
using Meterist.Core.Vendors;
using Meterist.Vendors.ClaudeEnterprise;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meterist.Data.Tests;

/// <summary>
/// Anthropic's 2026-12-22 notice: cost can show up before its product or person is known, a later refresh assigns it, and
/// saved rows should be replaced, not merged, so the same cost is not counted twice. These run the real Claude Enterprise
/// extractor, both normalizers, the real extraction service and the real EF repositories against a throwaway database
/// <i>file</i> (never the live one), with synthetic people and scripted responses, and read the result back with a new context.
/// <para>
/// The figure that must hold after a pull that covers the days: a day's per-person rows add up to that day's usage in the
/// daily record, because both come from the same response. For a day the response is not known to be complete for, nothing
/// stored is removed, so the per-person rows may briefly add up to more until a later refresh covers it.
/// </para>
/// </summary>
public sealed class ClaudeEnterpriseAttributionRefreshTests : IDisposable
{
    private static readonly Guid Vendor = VendorCatalog.ClaudeEnterprise.Id;
    private static readonly DateOnly Day = new(2026, 11, 3);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meterist-test-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public ClaudeEnterpriseAttributionRefreshTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "throwaway.db");

        using var context = NewContext();
        context.Database.Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder that cannot be removed right now is not a test failure.
        }
    }

    [Fact]
    public async Task CostThatIsLaterAssignedToAPerson_LeavesNoStaleUnattributedRow_AndPerPersonFiguresStillAddUp()
    {
        var ct = TestContext.Current.CancellationToken;
        var period = new DateRange(Day, Day);

        // First report: $1.00 with no product and no actor yet. Second report: the same $1.00, now assigned.
        await PullAsync([Row(Day, 1.00m, userId: null, product: null)], period, AllDays(period), ct: ct);
        await PullAsync([Row(Day, 1.00m, userId: "user-test-a")], period, AllDays(period), ct: ct);

        Assert.Equal(1.00m, await DailyUsageAsync("t1", Day, ct));
        var perPerson = await PerPersonAsync("t1", period, ct);
        Assert.Equal(1.00m, perPerson.Sum(r => r.Amount));
        Assert.Equal(["user-test-a"], perPerson.Select(r => r.UserId));
    }

    [Fact]
    public async Task CostThatIsPartlyReassigned_KeepsBothRows_AndTheySumToTheDailyUsage()
    {
        var ct = TestContext.Current.CancellationToken;
        var period = new DateRange(Day, Day);

        await PullAsync([Row(Day, 1.00m, userId: null, product: null)], period, AllDays(period), ct: ct);
        await PullAsync(
            [Row(Day, 0.25m, userId: null, product: null), Row(Day, 0.75m, userId: "user-test-a")], period, AllDays(period), ct: ct);

        Assert.Equal(1.00m, await DailyUsageAsync("t1", Day, ct));
        var perPerson = await PerPersonAsync("t1", period, ct);
        Assert.Equal(1.00m, perPerson.Sum(r => r.Amount));
        Assert.Equal(0.25m, perPerson.Single(r => r.UserId == ClaudeEnterpriseUserUsageNormalizer.UnattributedUserId).Amount);
        Assert.Equal(0.75m, perPerson.Single(r => r.UserId == "user-test-a").Amount);
    }

    [Fact]
    public async Task ACoveredDayThatLaterComesBackEmpty_LosesItsStalePerPersonRows()
    {
        var ct = TestContext.Current.CancellationToken;
        var period = new DateRange(Day, Day);

        await PullAsync([Row(Day, 1.00m, userId: null, product: null), Row(Day, 2.00m, userId: "user-test-a")], period, AllDays(period), ct: ct);
        await PullAsync([], period, AllDays(period), ct: ct);

        Assert.Empty(await PerPersonAsync("t1", period, ct));
        Assert.Equal(0m, await DailyUsageAsync("t1", Day, ct));
    }

    [Fact]
    public async Task RepeatingTheSameResponse_ChangesNothing_AndDoesNotDuplicateCharges()
    {
        var ct = TestContext.Current.CancellationToken;
        var period = new DateRange(Day, Day);
        var rows = new[] { Row(Day, 0.25m, userId: null, product: null), Row(Day, 0.75m, userId: "user-test-a") };

        await PullAsync(rows, period, AllDays(period), ct: ct);
        var first = await PerPersonAsync("t1", period, ct);
        await PullAsync(rows, period, AllDays(period), ct: ct);
        var second = await PerPersonAsync("t1", period, ct);

        Assert.Equal(first.Select(r => (r.UserId, r.Amount)), second.Select(r => (r.UserId, r.Amount)));
        Assert.Equal(1.00m, second.Sum(r => r.Amount));
        Assert.Equal(1.00m, await DailyUsageAsync("t1", Day, ct));
    }

    [Fact]
    public async Task APullForOneDay_LeavesAnotherDayAndAnotherTenantAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var nextDay = Day.AddDays(1);

        // Two days for t1, one day for t2, each holding unattributed cost.
        await PullAsync(
            [Row(Day, 1.00m, userId: null, product: null), Row(nextDay, 2.00m, userId: null, product: null)],
            new DateRange(Day, nextDay), AllDays(new DateRange(Day, nextDay)), ct: ct);
        await PullAsync([Row(Day, 3.00m, userId: null, product: null)], new DateRange(Day, Day), [Day], tenant: "t2", ct: ct);

        // A later report for t1's first day only, with the cost now assigned.
        await PullAsync([Row(Day, 1.00m, userId: "user-test-a")], new DateRange(Day, Day), [Day], ct: ct);

        var second = await PerPersonAsync("t1", new DateRange(nextDay, nextDay), ct);
        Assert.Equal(2.00m, Assert.Single(second).Amount);

        var otherTenant = await PerPersonAsync("t2", new DateRange(Day, Day), ct);
        var kept = Assert.Single(otherTenant);
        Assert.Equal(ClaudeEnterpriseUserUsageNormalizer.UnattributedUserId, kept.UserId);
        Assert.Equal(3.00m, kept.Amount);
    }

    [Fact]
    public async Task WhenTheResponseCannotSayItIsComplete_NothingStoredIsRemoved()
    {
        var ct = TestContext.Current.CancellationToken;
        var period = new DateRange(Day, Day);

        await PullAsync([Row(Day, 1.00m, userId: null, product: null)], period, AllDays(period), ct: ct);

        // Coverage unknown (null), as from the legacy report or a response that came back incomplete: rows are inserted
        // and updated only. The old unattributed row stays beside the new one, which is the pre-fix behaviour and the safe side.
        await PullAsync([Row(Day, 1.00m, userId: "user-test-a")], period, covered: null, ct: ct);

        var perPerson = await PerPersonAsync("t1", period, ct);
        Assert.Equal(
            new[] { ClaudeEnterpriseUserUsageNormalizer.UnattributedUserId, "user-test-a" }.Order(StringComparer.Ordinal),
            perPerson.Select(r => r.UserId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ADayThatIsNotYetCovered_KeepsItsRows_UntilALaterPullCoversIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var nextDay = Day.AddDays(1);
        var both = new DateRange(Day, nextDay);

        await PullAsync(
            [Row(Day, 1.00m, userId: null, product: null), Row(nextDay, 2.00m, userId: null, product: null)], both, AllDays(both), ct: ct);

        // The report has not been refreshed past the second day: only the first is covered.
        IReadOnlyDictionary<string, object?>[] assigned = [Row(Day, 1.00m, userId: "user-test-a"), Row(nextDay, 2.00m, userId: "user-test-a")];
        await PullAsync(assigned, both, [Day], ct: ct);

        Assert.Equal(["user-test-a"], (await PerPersonAsync("t1", new DateRange(Day, Day), ct)).Select(r => r.UserId));
        Assert.Equal(2, (await PerPersonAsync("t1", new DateRange(nextDay, nextDay), ct)).Count);

        // The next pull is refreshed past it, and the day settles.
        await PullAsync(assigned, both, AllDays(both), ct: ct);

        Assert.Equal(["user-test-a"], (await PerPersonAsync("t1", new DateRange(nextDay, nextDay), ct)).Select(r => r.UserId));
        Assert.Equal(3.00m, (await PerPersonAsync("t1", both, ct)).Sum(r => r.Amount));
    }

    [Fact]
    public async Task ADayWithACostRowThatCouldNotBeRead_IsUnknown_SoNothingIsWrittenForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var nextDay = Day.AddDays(1);
        var both = new DateRange(Day, nextDay);

        // A good figure is stored for the first day only.
        await PullAsync([Row(Day, 2.00m, userId: "user-test-a")], new DateRange(Day, Day), AllDays(new DateRange(Day, Day)), ct: ct);

        // The next report has a row for each day with no cost amount: the client returns it as zero dollars, reports neither
        // day as covered, and flags both as unreliable.
        await PullAsync(
            [Row(Day, 0m, userId: "user-test-a"), Row(nextDay, 0m, userId: "user-test-a")],
            both, covered: [], unreliable: [Day, nextDay], ct: ct);

        // The first day keeps its real total (Claude's daily records are overwritten on every pull, so a $0 here would
        // have replaced it) and its per-person row. The second day is unknown, not empty: no daily record, no seat fee,
        // no per-person row was created for it.
        Assert.Equal(2.00m, await DailyUsageAsync("t1", Day, ct));
        Assert.Empty(await DailyRecordsAsync("t1", new DateRange(nextDay, nextDay), ct));

        var kept = Assert.Single(await PerPersonAsync("t1", both, ct));
        Assert.Equal(Day, kept.Date);
        Assert.Equal(2.00m, kept.Amount);
    }

    [Fact]
    public async Task AWindowWhoseDayCouldNotBeRead_WritesNothingForAnyOfItsDays_NotEvenTheEmptyOnes()
    {
        var ct = TestContext.Current.CancellationToken;
        var nextDay = Day.AddDays(1);
        var both = new DateRange(Day, nextDay);
        await PullAsync([Row(Day, 4.00m, userId: "user-test-a")], new DateRange(Day, Day), AllDays(new DateRange(Day, Day)), ct: ct);

        // A row whose day cannot be read taints the whole window. The client left that row out, so both days look empty here,
        // but empty is exactly what they must not be stored as.
        await PullAsync([], both, covered: [], unreliable: [Day, nextDay], ct: ct);

        Assert.Equal(4.00m, await DailyUsageAsync("t1", Day, ct));
        Assert.Empty(await DailyRecordsAsync("t1", new DateRange(nextDay, nextDay), ct));
        Assert.Equal(4.00m, Assert.Single(await PerPersonAsync("t1", both, ct)).Amount);
    }

    [Fact]
    public async Task ADayBeforeWhereThePullActuallyStarted_KeepsItsStoredTotalAndPerPersonRows_InsteadOfBecomingAZeroDay()
    {
        var ct = TestContext.Current.CancellationToken;
        var nextDay = Day.AddDays(1);
        var both = new DateRange(Day, nextDay);

        // A real day, stored earlier while the API could still be asked about it.
        await PullAsync([Row(Day, 5.00m, userId: "user-test-a")], new DateRange(Day, Day), AllDays(new DateRange(Day, Day)), ct: ct);

        // Now the same run asks from that day, but the API only accepts the second day on: the first was never read.
        await PullAsync([Row(nextDay, 1.00m, userId: "user-test-a")], both, [nextDay], effectiveStart: nextDay, ct: ct);

        // The first day was not filled in as empty, so its total and its per-person row are as they were...
        Assert.Equal(5.00m, await DailyUsageAsync("t1", Day, ct));
        var kept = Assert.Single(await PerPersonAsync("t1", new DateRange(Day, Day), ct));
        Assert.Equal(5.00m, kept.Amount);
        // ... and the day the API was asked about is stored normally.
        Assert.Equal(1.00m, await DailyUsageAsync("t1", nextDay, ct));
    }

    [Fact]
    public async Task ADryRun_ReportsTheRemovalAndChangesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var period = new DateRange(Day, Day);
        await PullAsync([Row(Day, 1.00m, userId: null, product: null)], period, AllDays(period), ct: ct);

        var result = await PullAsync([Row(Day, 1.00m, userId: "user-test-a")], period, AllDays(period), dryRun: true, ct: ct);

        // The person's row would be inserted and the unattributed one removed.
        Assert.Equal(new UserUsageUpsertResult(1, 0, 0, 1), result.UserUsage);
        var stored = await PerPersonAsync("t1", period, ct);
        Assert.Equal([ClaudeEnterpriseUserUsageNormalizer.UnattributedUserId], stored.Select(r => r.UserId));
    }

    private async Task<VendorExtractionResult> PullAsync(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        DateRange period,
        IReadOnlyCollection<DateOnly>? covered,
        string tenant = "t1",
        bool dryRun = false,
        IReadOnlyCollection<DateOnly>? unreliable = null,
        DateOnly? effectiveStart = null,
        CancellationToken ct = default)
    {
        // A fresh context per run, like one CLI invocation.
        await using var context = NewContext();
        var extractor = new ClaudeEnterpriseSpendExtractor(
            new FixedSecretStore(), new ScriptedCostRepository(rows, covered, unreliable, effectiveStart),
            NullLogger<ClaudeEnterpriseSpendExtractor>.Instance);

        var service = new SpendExtractionService(
            [extractor],
            [new ClaudeEnterpriseSpendNormalizer(NullLogger<ClaudeEnterpriseSpendNormalizer>.Instance)],
            new EfRawExtractionRepository(context),
            new EfDailySpendRepository(context),
            new EfVendorRateConfigRepository(context),
            NullLogger<SpendExtractionService>.Instance,
            userUsageNormalizers: [new ClaudeEnterpriseUserUsageNormalizer(NullLogger<ClaudeEnterpriseUserUsageNormalizer>.Instance)],
            userDailyUsageRepository: new EfUserDailyUsageRepository(context));

        var result = Assert.Single(await service.ExtractAsync(tenant, period, Vendor, ct, dryRun));
        Assert.Equal(VendorExtractionStatus.Succeeded, result.Status);
        return result;
    }

    private async Task<decimal> DailyUsageAsync(string tenant, DateOnly day, CancellationToken ct)
    {
        await using var context = NewContext();
        var records = await new EfDailySpendRepository(context).GetAsync(tenant, Vendor, new DateRange(day, day), ct);
        return Assert.Single(records).UsageOrOverage;
    }

    private async Task<IReadOnlyList<DailySpendRecord>> DailyRecordsAsync(string tenant, DateRange range, CancellationToken ct)
    {
        await using var context = NewContext();
        return await new EfDailySpendRepository(context).GetAsync(tenant, Vendor, range, ct);
    }

    private async Task<IReadOnlyList<UserDailyUsageRecord>> PerPersonAsync(string tenant, DateRange range, CancellationToken ct)
    {
        await using var context = NewContext();
        return await new EfUserDailyUsageRepository(context).GetAsync(tenant, Vendor, range, ct);
    }

    private MeteristDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MeteristDbContext>().UseSqlite($"Data Source={_path}").Options);

    private static IReadOnlyCollection<DateOnly> AllDays(DateRange period) => period.EnumerateDays().ToList();

    // The same keys the HTTP client writes: the actor type is present (null when there is no actor), as is the product.
    private static IReadOnlyDictionary<string, object?> Row(DateOnly date, decimal dollars, string? userId, string? product = "chat") =>
        new Dictionary<string, object?>
        {
            [ClaudeAnalyticsCostRowFields.RecordDate] = date,
            [ClaudeAnalyticsCostRowFields.AmountUsd] = dollars,
            [ClaudeAnalyticsCostRowFields.UserId] = userId,
            [ClaudeAnalyticsCostRowFields.UserEmail] = null,
            [ClaudeAnalyticsCostRowFields.UserName] = null,
            [ClaudeAnalyticsCostRowFields.Product] = product,
            [ClaudeAnalyticsCostRowFields.Requests] = 1L,
            [ClaudeAnalyticsCostRowFields.ActorType] = userId is null ? null : "user_actor",
            [ClaudeAnalyticsCostRowFields.ActorDeleted] = null,
        };

    // A scripted source that reports coverage, as the real client does; null coverage is a source that cannot say.
    private sealed class ScriptedCostRepository(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyCollection<DateOnly>? covered,
        IReadOnlyCollection<DateOnly>? unreliable = null,
        DateOnly? effectiveStart = null) : IClaudeAnalyticsCostReportRepository
    {
        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryUserCostRowsAsync(
            string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default) =>
            Task.FromResult(rows);

        public Task<ClaudeCostPull> QueryUserCostPullAsync(
            string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ClaudeCostPull(rows, covered, [], unreliable, effectiveStart));
    }

    private sealed class FixedSecretStore : ISecretStore
    {
        public Task<string?> GetCredentialAsync(string tenantId, Guid vendorId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("test-analytics-key");

        public Task SetCredentialAsync(string tenantId, Guid vendorId, string credential, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}

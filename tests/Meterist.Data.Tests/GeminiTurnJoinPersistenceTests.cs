using Meterist.Core.Models;
using Meterist.Core.Persistence;
using Meterist.Core.Vendors;
using Meterist.Vendors.GeminiEnterprise;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Meterist.Data.Tests;

/// <summary>
/// What the Gemini join produces must be accepted by the real turn repository, whatever the sources hand it: one odd value in a
/// pull must not fail the whole batch, and joining the same inputs again must read as unchanged. Run through the real validation
/// rather than a copy of its rules. All values are invented.
/// </summary>
public class GeminiTurnJoinPersistenceTests : IDisposable
{
    private static readonly Guid Vendor = VendorCatalog.GeminiEnterprise.Id;
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly MeteristDbContext _context;
    private readonly EfTurnRepository _repository;

    public GeminiTurnJoinPersistenceTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _context = new MeteristDbContext(new DbContextOptionsBuilder<MeteristDbContext>().UseSqlite(_connection).Options);
        _context.Database.Migrate();
        _repository = new EfTurnRepository(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private static (AuditTurnEntry[] Entries, TurnTrace[] Traces) WorstCase()
    {
        var odd = new AuditTurnEntry
        {
            Timestamp = T0, TraceId = "TRACE-ODD", AppId = "app-1", UserPrincipal = new string('U', 400) + "@Example.test", InsertId = new string('i', 300),
            SessionId = new string('s', 300), Model = new string('m', 300), RequestedModel = new string('r', 300), AnswerState = new string('a', 300),
            PromptText = "synthetic prompt",
        };
        var blankUser = new AuditTurnEntry { Timestamp = T0.AddSeconds(1), TraceId = "trace-nouser", AppId = "app-1", UserPrincipal = "  " };
        var workforce = new AuditTurnEntry
        {
            Timestamp = T0.AddSeconds(2), TraceId = "trace-wf", AppId = "app-1",
            UserPrincipal = "principal://iam.googleapis.com/locations/global/workforcePools/pool-1/subject/Ann@Example.test",
        };
        var duplicate = new AuditTurnEntry { Timestamp = T0.AddSeconds(3), TraceId = "trace-wf", AppId = "app-1", Model = "model-a" };
        var unusable = new AuditTurnEntry { Timestamp = T0, TraceId = new string('t', 200), AppId = "app-1" };

        TurnTrace[] traces =
        [
            new() { TraceId = "trace-odd", StartedAt = T0, DurationMs = 10, Steps = [new TraceStep { Kind = TurnStepKind.GenerateContent, Name = new string('n', 400), InputTokens = 5, OutputTokens = 1 }] },
            new() { TraceId = "trace-wf", StartedAt = T0, DurationMs = -4, Steps = [new TraceStep { Kind = TurnStepKind.ExecuteTool, Name = "execute_tool x" }] },
        ];
        return ([odd, blankUser, workforce, duplicate, unusable], traces);
    }

    [Fact]
    public async Task WorstCaseSourceValues_AreAcceptedByTheRealRepository_AndAReJoinIsUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var (entries, traces) = WorstCase();

        var joined = GeminiTurnJoiner.Join("t1", Vendor, entries, traces);
        var plan = await _repository.PlanUpsertAsync("t1", Vendor, joined.Turns, ct);   // the real validation, with nothing written
        var stored = await _repository.UpsertAsync("t1", Vendor, joined.Turns, ct);

        Assert.Equal(1, joined.InvalidEntries);
        Assert.Equal(3, joined.Turns.Count);
        Assert.Equal(new TurnUpsertResult(3, 0, 0), plan);
        Assert.Equal(plan, stored);

        // The same sources again, in another order: nothing to change.
        _context.ChangeTracker.Clear();
        var again = GeminiTurnJoiner.Join("t1", Vendor, entries.Reverse(), traces.Reverse());
        Assert.Equal(new TurnUpsertResult(0, 0, 3), await _repository.UpsertAsync("t1", Vendor, again.Turns, ct));
    }

    [Fact]
    public async Task AWorkforcePrincipalAndABlankUser_AreStoredAsTheSubjectAndTheUnknownUser()
    {
        var ct = TestContext.Current.CancellationToken;
        var (entries, traces) = WorstCase();
        await _repository.UpsertAsync("t1", Vendor, GeminiTurnJoiner.Join("t1", Vendor, entries, traces).Turns, ct);
        _context.ChangeTracker.Clear();

        var stored = await _repository.QueryAsync(new TurnQuery("t1", Vendor), ct);

        Assert.Equal("ann@example.test", stored.Single(t => t.TraceId == "trace-wf").UserId);
        Assert.Equal("(unknown)", stored.Single(t => t.TraceId == "trace-nouser").UserId);
        Assert.Equal("model-a", stored.Single(t => t.TraceId == "trace-wf").AuditModel);   // the duplicate's model filled the gap
    }
}

using Meterist.Core.Models;
using Meterist.Core.Vendors;
using Meterist.Vendors.GeminiEnterprise;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

/// <summary>The Gemini turn source with fakes for the audit log, Trace and the app settings. Every person, prompt and id is invented.</summary>
public class GeminiEnterpriseTurnSourceTests
{
    private const string PromptSentinel = "SENTINEL-PROMPT-DO-NOT-LEAK";
    private static readonly DateTime From = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);

    private static string CredentialJson(bool capture = false, bool turnSettings = true) =>
        "{ \"ServiceAccountJson\": \"{}\", \"BillingProjectId\": \"b\", \"BillingDatasetId\": \"d\", \"BillingTableId\": \"t\", "
        + "\"DiscoveryEngineProjectId\": \"proj-1\""
        + (turnSettings ? ", \"AppId\": \"app-1\"" : string.Empty)
        + $", \"PromptCapture\": {(capture ? "true" : "false")} }}";

    private static async Task<(GeminiEnterpriseTurnSource Source, FakeAudit Audit, FakeTraces Traces, FakeSettings Settings)> Build(
        string credentialJson, FakeAudit? audit = null, FakeTraces? traces = null, FakeSettings? settings = null)
    {
        var secrets = new FakeSecretStore();
        await secrets.SetCredentialAsync("t1", VendorCatalog.GeminiEnterprise.Id, credentialJson);
        audit ??= new FakeAudit();
        traces ??= new FakeTraces();
        settings ??= new FakeSettings();
        return (new GeminiEnterpriseTurnSource(secrets, audit, traces, settings), audit, traces, settings);
    }

    private static AuditTurnEntry Entry(string trace, string? prompt = null, bool elided = false) => new()
    {
        Timestamp = From.AddHours(1), TraceId = trace, AppId = "app-1", UserPrincipal = "Ann@Example.test", SelectionMode = TurnSelectionMode.Auto,
        Model = "model-a", PromptText = prompt, ContentElided = elided,
    };

    private static TurnTrace Trace(string id) => new()
    {
        TraceId = id, StartedAt = From.AddHours(1), DurationMs = 100,
        Steps = [new TraceStep { Kind = TurnStepKind.GenerateContent, Name = "model-b", InputTokens = 10, OutputTokens = 2 }],
    };

    [Fact]
    public async Task Fetch_JoinsTheAuditEntriesToTheTraces_AndAppliesTheRunLabel()
    {
        var (source, _, _, _) = await Build(
            CredentialJson(),
            new FakeAudit { Entries = [Entry("a"), Entry("b")] },
            new FakeTraces { Traces = [Trace("a"), Trace("other")] });

        var fetch = await source.FetchTurnsAsync("t1", From, To, "run-1", TestContext.Current.CancellationToken);

        Assert.Equal(["a", "b"], fetch.Turns.Select(t => t.TraceId));
        Assert.Equal(("ann@example.test", "run-1"), (fetch.Turns[0].UserId, fetch.Turns[0].RunLabel));
        Assert.True(fetch.Turns[0].Traced);
        Assert.False(fetch.Turns[1].Traced);
        Assert.Equal((1, 1), (fetch.UntracedTurns, fetch.UnmatchedTraces));
        Assert.Equal(VendorCatalog.GeminiEnterprise.Id, fetch.Turns[0].VendorId);
        Assert.Equal("t1", fetch.Turns[0].TenantId);
    }

    [Fact]
    public async Task Fetch_ReadsTheWindowFromTheAuditLog_AndWidensTheTraceWindowABit()
    {
        var secrets = new FakeSecretStore();
        await secrets.SetCredentialAsync("t1", VendorCatalog.GeminiEnterprise.Id, CredentialJson());
        var audit = new FakeAudit();
        var traces = new FakeTraces();
        var source = new GeminiEnterpriseTurnSource(secrets, audit, traces, new FakeSettings(), new FixedClock(To));

        await source.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);

        Assert.Equal((From, To), (audit.Since, audit.Until));
        Assert.Equal(From.AddMinutes(-10), traces.Since);
        Assert.Equal(To.AddMinutes(10), traces.Until);
    }

    [Fact]
    public async Task Fetch_ForAWindowNearThirtyDays_ShrinksTheMarginSoTheTraceReadStaysLegal()
    {
        var secrets = new FakeSecretStore();
        await secrets.SetCredentialAsync("t1", VendorCatalog.GeminiEnterprise.Id, CredentialJson());
        var traces = new FakeTraces();
        var source = new GeminiEnterpriseTurnSource(secrets, new FakeAudit(), traces, new FakeSettings(), new FixedClock(From.AddDays(30)));

        await source.FetchTurnsAsync("t1", From, From.AddDays(30), null, TestContext.Current.CancellationToken);
        Assert.Equal((From, From.AddDays(30)), (traces.Since, traces.Until));

        await source.FetchTurnsAsync("t1", From, From.AddDays(29).AddHours(23), null, TestContext.Current.CancellationToken);
        Assert.True(traces.Until - traces.Since <= TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task Fetch_APromptComesThroughOnlyWhatTheClientGave_AndTheCredentialSaysSo()
    {
        var (on, _, _, _) = await Build(CredentialJson(capture: true), new FakeAudit { Entries = [Entry("a", PromptSentinel)] });
        var (off, audit, _, _) = await Build(CredentialJson(capture: false), new FakeAudit { Entries = [Entry("a", null)] });

        var withPrompt = await on.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);
        await off.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);

        Assert.Equal(PromptSentinel, withPrompt.Turns[0].PromptText);
        Assert.False(audit.ReceivedCredential!.PromptCapture);   // the client was told not to read prompts
    }

    [Fact]
    public async Task Fetch_WarnsFromTheSettings_AndAboutElidedPrompts_OnlyWithCaptureOn()
    {
        var settings = new FakeSettings { State = new EngineObservabilityState { Observability = ObservabilitySetting.Enabled, ContentLogging = ObservabilitySetting.Disabled } };
        var (on, _, _, _) = await Build(CredentialJson(capture: true), new FakeAudit { Entries = [Entry("a", elided: true)] }, settings: settings);
        var (off, _, _, _) = await Build(CredentialJson(capture: false), new FakeAudit { Entries = [Entry("a", elided: true)] }, settings: settings);

        var withCapture = await on.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);
        var without = await off.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);

        Assert.Equal(1, withCapture.ElidedPrompts);
        Assert.Contains(withCapture.Warnings, w => w.Contains("appears to be off"));
        Assert.Contains(withCapture.Warnings, w => w.Contains("placeholder"));
        Assert.Equal(0, without.ElidedPrompts);
        Assert.Empty(without.Warnings);
    }

    [Fact]
    public async Task Fetch_UnreadableSettings_AreAWarning_NotAFailure_AndNothingFromTheExceptionIsShown()
    {
        var settings = new FakeSettings { Throws = new InvalidOperationException(PromptSentinel + " from the settings client") };
        var (source, _, _, _) = await Build(CredentialJson(), new FakeAudit { Entries = [Entry("a")] }, settings: settings);

        var fetch = await source.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);

        Assert.Single(fetch.Turns);
        Assert.Equal([TurnCaptureWarnings.SettingsUnreadable], fetch.Warnings);
        Assert.DoesNotContain(fetch.Warnings, w => w.Contains(PromptSentinel));
    }

    [Fact]
    public async Task Fetch_ASettingsTimeout_IsAWarning_ButACallerCancellationIsNotSwallowed()
    {
        // An HttpClient timeout surfaces as a TaskCanceledException while the caller's token is still live: a warning.
        var timeout = new FakeSettings { Throws = new TaskCanceledException("timed out") };
        var (timesOut, _, _, _) = await Build(CredentialJson(), new FakeAudit { Entries = [Entry("a")] }, settings: timeout);

        var fetch = await timesOut.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);

        Assert.Single(fetch.Turns);
        Assert.Equal([TurnCaptureWarnings.SettingsUnreadable], fetch.Warnings);

        // The caller itself cancelling is not a warning.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var cancelled = new FakeSettings { Throws = new OperationCanceledException(cts.Token) };
        var (source, _, _, _) = await Build(CredentialJson(), settings: cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.FetchTurnsAsync("t1", From, To, null, cts.Token));
    }

    [Fact]
    public async Task Fetch_NeverAsksTraceForAStartOlderThanItKeeps()
    {
        var secrets = new FakeSecretStore();
        await secrets.SetCredentialAsync("t1", VendorCatalog.GeminiEnterprise.Id, CredentialJson());
        var traces = new FakeTraces();
        var now = From.AddDays(30);
        var source = new GeminiEnterpriseTurnSource(secrets, new FakeAudit(), traces, new FakeSettings(), new FixedClock(now));

        // The window starts exactly at the retention limit; the margin must not push the trace start before it.
        await source.FetchTurnsAsync("t1", From, From.AddDays(1), null, TestContext.Current.CancellationToken);

        Assert.Equal(From, traces.Since);
        Assert.Equal(From.AddDays(1).AddMinutes(10), traces.Until);
    }

    [Fact]
    public async Task Fetch_TheMarginStillApplies_WhenTheWindowIsWellInsideTheRetention()
    {
        var secrets = new FakeSecretStore();
        await secrets.SetCredentialAsync("t1", VendorCatalog.GeminiEnterprise.Id, CredentialJson());
        var traces = new FakeTraces();
        var source = new GeminiEnterpriseTurnSource(secrets, new FakeAudit(), traces, new FakeSettings(), new FixedClock(From.AddDays(2)));

        await source.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);

        Assert.Equal(From.AddMinutes(-10), traces.Since);
    }

    [Fact]
    public async Task Fetch_CountsWhatWasSkippedAcrossTheSources()
    {
        var (source, _, _, _) = await Build(
            CredentialJson(),
            new FakeAudit { Entries = [Entry("a"), Entry("a")], Skipped = 2 },
            new FakeTraces { Traces = [Trace("a")], Skipped = 3 });

        var fetch = await source.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken);

        Assert.Single(fetch.Turns);
        Assert.Equal(1, fetch.DuplicateEntries);
        Assert.Equal(5, fetch.SkippedEntries);
    }

    [Fact]
    public async Task Fetch_WithoutTheTurnSettings_SaysItIsNotSetUp_AndReadsNothing()
    {
        var (source, audit, traces, settings) = await Build(CredentialJson(turnSettings: false));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken));

        Assert.Contains("turn capture is not set up", error.Message);
        Assert.Equal((0, 0, 0), (audit.Calls, traces.Calls, settings.Calls));
    }

    [Fact]
    public async Task Fetch_AMissingCredential_FailsWithoutEchoingAnything()
    {
        var source = new GeminiEnterpriseTurnSource(new FakeSecretStore(), new FakeAudit(), new FakeTraces(), new FakeSettings());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken));

        Assert.Contains("No Gemini Enterprise credential", error.Message);
    }

    [Fact]
    public async Task Fetch_AFailedAuditOrTraceRead_FailsTheWholePull_NoPartialTurns()
    {
        var (auditFails, _, _, _) = await Build(CredentialJson(), new FakeAudit { Throws = new InvalidOperationException("audit failed") });
        var (traceFails, _, _, _) = await Build(CredentialJson(), traces: new FakeTraces { Throws = new InvalidOperationException("trace failed") });

        await Assert.ThrowsAsync<InvalidOperationException>(() => auditFails.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => traceFails.FetchTurnsAsync("t1", From, To, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void TheSource_IsTheGeminiVendors() =>
        Assert.Equal(VendorCatalog.GeminiEnterprise.Id, new GeminiEnterpriseTurnSource(new FakeSecretStore(), new FakeAudit(), new FakeTraces(), new FakeSettings()).VendorId);

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private sealed class FakeAudit : IGeminiAuditLogRepository
    {
        public IReadOnlyList<AuditTurnEntry> Entries { get; init; } = [];

        public int Skipped { get; init; }

        public Exception? Throws { get; init; }

        public int Calls { get; private set; }

        public DateTime Since { get; private set; }

        public DateTime Until { get; private set; }

        public GeminiCredential? ReceivedCredential { get; private set; }

        public Task<AuditLogReadResult> ListTurnEntriesAsync(GeminiCredential credential, DateTime since, DateTime until, CancellationToken cancellationToken = default)
        {
            Calls++;
            (ReceivedCredential, Since, Until) = (credential, since, until);
            return Throws is not null ? throw Throws : Task.FromResult(new AuditLogReadResult { Entries = Entries, SkippedEntries = Skipped });
        }
    }

    private sealed class FakeTraces : IGeminiTraceRepository
    {
        public IReadOnlyList<TurnTrace> Traces { get; init; } = [];

        public int Skipped { get; init; }

        public Exception? Throws { get; init; }

        public int Calls { get; private set; }

        public DateTime Since { get; private set; }

        public DateTime Until { get; private set; }

        public Task<TraceReadResult> ListTurnTracesAsync(GeminiCredential credential, DateTime since, DateTime until, CancellationToken cancellationToken = default)
        {
            Calls++;
            (Since, Until) = (since, until);
            return Throws is not null ? throw Throws : Task.FromResult(new TraceReadResult { Traces = Traces, SkippedTraces = Skipped });
        }
    }

    private sealed class FakeSettings : IGeminiEngineSettingsRepository
    {
        public EngineObservabilityState State { get; init; } = new() { Observability = ObservabilitySetting.Enabled, ContentLogging = ObservabilitySetting.Enabled };

        public Exception? Throws { get; init; }

        public int Calls { get; private set; }

        public Task<EngineObservabilityState> GetObservabilityAsync(GeminiCredential credential, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Throws is not null ? throw Throws : Task.FromResult(State);
        }
    }
}

using Meterist.Core.Secrets;
using Meterist.Core.Vendors;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// Gemini Enterprise's assistant turns for a window: the user-activity audit log (who sent what, in which mode, which model the log
/// recorded) joined to Cloud Trace (the model calls and tokens behind each turn), read with the tenant's service account and
/// nothing else. Read-only: it never changes the app or its project. A credential without the turn settings is reported as not set
/// up. Prompt text comes through only when the credential's <c>PromptCapture</c> is on.
/// <para>
/// The app's observability settings are read first so a pull that finds nothing can say why (logging off, content logging off); if
/// they cannot be read the pull goes on with a warning. The trace window is widened a little each side, because a trace starts
/// before the log entry that describes it; the join keeps only traces with a log entry in the requested window.
/// </para>
/// </summary>
public sealed class GeminiEnterpriseTurnSource : IVendorTurnSource
{
    // A trace starts when the request does, a little before the log entry for it. Widened by this much each side (less if the window
    // is already near the 30 days the trace API can serve).
    private static readonly TimeSpan TraceMargin = TimeSpan.FromMinutes(10);

    private readonly ISecretStore _secretStore;
    private readonly IGeminiAuditLogRepository _audit;
    private readonly IGeminiTraceRepository _traces;
    private readonly IGeminiEngineSettingsRepository _settings;
    private readonly TimeProvider _timeProvider;

    public GeminiEnterpriseTurnSource(
        ISecretStore secretStore,
        IGeminiAuditLogRepository audit,
        IGeminiTraceRepository traces,
        IGeminiEngineSettingsRepository settings,
        TimeProvider? timeProvider = null)
    {
        _secretStore = secretStore;
        _audit = audit;
        _traces = traces;
        _settings = settings;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Guid VendorId => VendorCatalog.GeminiEnterprise.Id;

    public async Task<TurnFetch> FetchTurnsAsync(
        string tenantId, DateTime since, DateTime until, string? runLabel, CancellationToken cancellationToken = default)
    {
        var credential = await GeminiCredentialLoader.LoadAsync(_secretStore, tenantId, cancellationToken).ConfigureAwait(false);
        if (!credential.HasTurnSettings)
        {
            throw new InvalidOperationException(
                $"The Gemini Enterprise credential for tenant '{tenantId}' has no DiscoveryEngineProjectId and AppId, so turn capture is not set up. "
                + "Add them (and PromptCapture, for a test tenant only) to the credential JSON and store it again; see the user guide.");
        }

        var warnings = new List<string>();
        try
        {
            var state = await _settings.GetObservabilityAsync(credential, cancellationToken).ConfigureAwait(false);
            warnings.AddRange(TurnCaptureWarnings.FromSettings(state, credential.PromptCapture));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The settings are a courtesy: the pull does not depend on them, so any failure (a timeout surfaces as a
            // TaskCanceledException) is a warning, unless the caller itself cancelled. The exception is not shown: its text is the
            // client's, and the message that matters is that they could not be read.
            warnings.Add(TurnCaptureWarnings.SettingsUnreadable);
        }

        var audit = await _audit.ListTurnEntriesAsync(credential, since, until, cancellationToken).ConfigureAwait(false);

        var span = until - since;
        var margin = TimeSpan.FromTicks(Math.Min(TraceMargin.Ticks, Math.Max(0, (HttpGeminiTraceRepository.MaxWindow - span).Ticks / 2)));

        // Never ask Cloud Trace for a start older than it keeps.
        var traceSince = since - margin;
        var oldest = _timeProvider.GetUtcNow().UtcDateTime - HttpGeminiTraceRepository.MaxWindow;
        if (traceSince < oldest)
        {
            traceSince = oldest < since ? oldest : since;
        }

        var traces = await _traces
            .ListTurnTracesAsync(credential, traceSince, until + margin, cancellationToken)
            .ConfigureAwait(false);

        var joined = GeminiTurnJoiner.Join(tenantId, VendorId, audit.Entries, traces.Traces, runLabel);

        if (credential.PromptCapture && TurnCaptureWarnings.FromElidedPrompts(joined.ElidedPrompts) is { } elided)
        {
            warnings.Add(elided);
        }

        return new TurnFetch
        {
            Turns = joined.Turns,
            Warnings = warnings,
            UntracedTurns = joined.UntracedTurns,
            // Traces of another app that the trace client already dropped are not counted again: these are traces left over after the join.
            UnmatchedTraces = joined.UnmatchedTraces,
            DuplicateEntries = joined.DuplicateEntries,
            SkippedEntries = audit.SkippedEntries + joined.InvalidEntries + traces.SkippedTraces,
            TurnsWithoutUser = joined.TurnsWithoutUser,
            ElidedPrompts = credential.PromptCapture ? joined.ElidedPrompts : 0,
        };
    }
}

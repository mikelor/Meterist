namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>A setting Meterist could read, read as off, or could not tell.</summary>
public enum ObservabilitySetting
{
    /// <summary>The Engine did not report the setting at all, so nothing can be said about it.</summary>
    Unknown = 0,

    Enabled = 1,

    Disabled = 2,
}

/// <summary>
/// The observability settings of a Gemini Enterprise app (engine), as read. Both are needed for turn capture: with
/// <see cref="Observability"/> off the user-activity log is not written, and with <see cref="ContentLogging"/> (the engine's
/// <c>sensitiveLoggingEnabled</c>) off the prompts in it are replaced by a placeholder.
/// </summary>
public sealed class EngineObservabilityState
{
    /// <summary>The engine's <c>observabilityEnabled</c>. When it is off the other setting is ignored by the vendor.</summary>
    public required ObservabilitySetting Observability { get; init; }

    /// <summary>The engine's <c>sensitiveLoggingEnabled</c>: whether prompts and responses are logged as text.</summary>
    public required ObservabilitySetting ContentLogging { get; init; }
}

/// <summary>Seam between turn capture and the read of a Gemini Enterprise app's observability settings.</summary>
public interface IGeminiEngineSettingsRepository
{
    /// <summary>
    /// Reads the credential's app and returns its observability settings. Read-only: nothing is ever written to the app. Throws
    /// with a message naming what to check when the app cannot be read.
    /// </summary>
    Task<EngineObservabilityState> GetObservabilityAsync(GeminiCredential credential, CancellationToken cancellationToken = default);
}

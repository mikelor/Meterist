namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// What turn capture should warn about, given the app's observability settings and what a pull saw. Pure text, with no user, prompt
/// or id in it, so every line is safe to print or log.
/// </summary>
public static class TurnCaptureWarnings
{
    /// <summary>Warnings from the settings alone, for a tenant whose prompt capture is <paramref name="promptCapture"/>.</summary>
    public static IReadOnlyList<string> FromSettings(EngineObservabilityState state, bool promptCapture)
    {
        var warnings = new List<string>();

        switch (state.Observability)
        {
            case ObservabilitySetting.Disabled:
                warnings.Add(
                    "Observability is off for the Gemini Enterprise app, so new turns are not being logged (turns logged earlier can still be read). "
                    + "Someone with admin rights has to turn it on; Meterist never changes the app.");
                break;
            case ObservabilitySetting.Unknown:
                warnings.Add(
                    "Could not tell whether observability is on for the Gemini Enterprise app (the app did not report its settings). "
                    + "If no turns come back, check it in the console.");
                break;
        }

        if (promptCapture && state.Observability == ObservabilitySetting.Enabled)
        {
            if (state.ContentLogging == ObservabilitySetting.Disabled)
            {
                warnings.Add(
                    "Prompt capture is on, but content logging (sensitive logging) appears to be off for the app, so the log probably holds a "
                    + "placeholder instead of each prompt and no prompt text can be captured.");
            }
            else if (state.ContentLogging == ObservabilitySetting.Unknown)
            {
                warnings.Add(
                    "Prompt capture is on, but it could not be read whether content logging is on for the app, so prompts may be missing.");
            }
        }

        return warnings;
    }

    /// <summary>A warning for a pull that, with prompt capture on, found prompts replaced by the placeholder; null when there were none.</summary>
    public static string? FromElidedPrompts(int elidedPrompts) =>
        elidedPrompts > 0
            ? $"{elidedPrompts} turn(s) had their prompt replaced by a placeholder in the log, which likely means content logging is off for the "
              + "app; those turns are stored without prompt text."
            : null;

    /// <summary>The warning for when the settings could not be read at all. The pull goes on without them.</summary>
    public const string SettingsUnreadable =
        "The app's observability settings could not be read, so Meterist cannot say whether logging is on. The pull continues without them.";
}

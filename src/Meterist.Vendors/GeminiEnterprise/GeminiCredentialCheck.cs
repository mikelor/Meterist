using System.Text.Json;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>The outcome of checking Gemini credential JSON before it is stored: the parsed credential, or why it is not usable, plus things worth knowing.</summary>
public sealed record GeminiCredentialCheckResult
{
    /// <summary>The parsed credential, or null when <see cref="Error"/> is set.</summary>
    public GeminiCredential? Credential { get; init; }

    /// <summary>Why the credential cannot be stored, or null. Names a setting and, for bad JSON, a line and column; never a value.</summary>
    public string? Error { get; init; }

    /// <summary>Things that do not stop it being stored but are probably not what was meant.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public bool IsValid => Error is null;
}

/// <summary>
/// Checks the JSON of a Gemini credential when it is stored (<c>credentials set</c>), so a hand-edited file fails with a clear message
/// now and not later inside billing extraction or a turn pull. The same shape the readers deserialize, checked field by field.
/// Messages and warnings name settings only: the credential holds a service account private key, so no value is ever echoed.
/// </summary>
public static class GeminiCredentialCheck
{
    private static readonly string[] RequiredStrings = ["ServiceAccountJson", "BillingProjectId", "BillingDatasetId", "BillingTableId"];

    private static readonly string[] OptionalStrings = ["DiscoveryEngineProjectId", "DiscoveryEngineLocation", "UserStoreId", "AppId"];

    private static readonly string[] Locations = ["global", "us", "eu"];

    public static GeminiCredentialCheckResult Check(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Fail("The Gemini Enterprise credential file is empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            // Position only: the message of the exception can quote what it found.
            return Fail(
                "The Gemini Enterprise credential is not valid JSON"
                + (ex.LineNumber is { } line ? $" (near line {line + 1}, column {(ex.BytePositionInLine ?? 0) + 1})" : string.Empty)
                + ". Check commas between fields and quotes around text.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail("The Gemini Enterprise credential must be a JSON object with the settings as fields.");
            }

            var known = new HashSet<string>(RequiredStrings.Concat(OptionalStrings).Append("PromptCapture"), StringComparer.Ordinal);
            var warnings = new List<string>();
            foreach (var property in root.EnumerateObject())
            {
                if (!known.Contains(property.Name))
                {
                    // A field name is a setting name, not a secret, but a long or odd one is cut off to keep the line readable.
                    var shown = property.Name.Length <= 40 ? property.Name : property.Name[..40] + "...";
                    warnings.Add($"The field '{shown}' is not one Meterist reads, so it is ignored. Check its spelling (names are case-sensitive).");
                }
            }

            foreach (var name in RequiredStrings)
            {
                if (!root.TryGetProperty(name, out var value))
                {
                    return Fail($"The Gemini Enterprise credential is missing {name}.");
                }

                if (value.ValueKind != JsonValueKind.String)
                {
                    return Fail(name == "ServiceAccountJson"
                        ? "ServiceAccountJson must be a string holding the text of the service account key file, not a nested object: "
                            + "build it with Get-Content -Raw on the key file (see the user guide)."
                        : $"{name} must be text in quotes.");
                }

                if (string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return Fail($"{name} is empty.");
                }
            }

            foreach (var name in OptionalStrings)
            {
                // DiscoveryEngineLocation and UserStoreId have defaults, so they are left out and not null; the others may be null.
                var mayBeNull = name is "DiscoveryEngineProjectId" or "AppId";
                if (root.TryGetProperty(name, out var value)
                    && !(value.ValueKind == JsonValueKind.String || (mayBeNull && value.ValueKind == JsonValueKind.Null)))
                {
                    return Fail($"{name} must be text in quotes (or left out).");
                }
            }

            if (root.TryGetProperty("PromptCapture", out var capture) && capture.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return Fail(
                    "PromptCapture must be true or false without quotes (\"PromptCapture\": true), "
                    + "or $true or $false when the file is built in PowerShell. Text such as \"true\" is not accepted.");
            }

            if (!IsJsonObjectText(root.GetProperty("ServiceAccountJson").GetString()!))
            {
                return Fail(
                    "ServiceAccountJson does not hold JSON text. It must be the contents of the service account key file, not its path.");
            }

            GeminiCredential? credential;
            try
            {
                credential = root.Deserialize<GeminiCredential>();
            }
            catch (JsonException)
            {
                return Fail("The Gemini Enterprise credential does not have the expected fields (see the user guide).");
            }

            if (credential is null)
            {
                return Fail("The Gemini Enterprise credential is empty.");
            }

            foreach (var (name, value) in new[]
            {
                ("DiscoveryEngineProjectId", credential.DiscoveryEngineProjectId),
                ("AppId", credential.AppId),
            })
            {
                if (value is not null && !GeminiIdentifiers.IsSafe(value))
                {
                    return Fail($"{name} is not a Google Cloud id: it may hold letters, digits and _ . : - only, up to 128 characters.");
                }
            }

            if (!Locations.Contains(credential.DiscoveryEngineLocation, StringComparer.Ordinal))
            {
                warnings.Add("DiscoveryEngineLocation is not global, us or eu (lowercase), which are the locations Google offers for Gemini Enterprise; check it matches where the app was created.");
            }

            if (!string.IsNullOrWhiteSpace(credential.AppId) && !credential.HasLicenseSettings)
            {
                warnings.Add("AppId is set but DiscoveryEngineProjectId is not, so turn capture is not set up. Add the project that owns the app.");
            }

            if (credential.PromptCapture && !credential.HasTurnSettings)
            {
                warnings.Add("PromptCapture is on but AppId and DiscoveryEngineProjectId are not both set, so no turns are read and it has no effect.");
            }

            if (credential.PromptCapture)
            {
                warnings.Add("PromptCapture is ON: the text of every prompt read for this tenant will be stored, unencrypted, in the Meterist database. Test tenants only.");
            }

            return new GeminiCredentialCheckResult { Credential = credential, Warnings = warnings };
        }
    }

    private static GeminiCredentialCheckResult Fail(string error) => new() { Error = error };

    private static bool IsJsonObjectText(string text)
    {
        try
        {
            using var inner = JsonDocument.Parse(text);
            return inner.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

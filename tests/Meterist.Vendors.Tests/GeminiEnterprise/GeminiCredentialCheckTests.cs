using System.Text.Json;
using Meterist.Vendors.GeminiEnterprise;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

/// <summary>
/// The check run by <c>credentials set</c> on Gemini credential JSON. Everything here is synthetic: the "private key" is a sentinel
/// that must never appear in an error or a warning.
/// </summary>
public class GeminiCredentialCheckTests
{
    private const string KeySentinel = "SENTINEL-PRIVATE-KEY-DO-NOT-LEAK";

    private static readonly string KeyJson = JsonSerializer.Serialize(new { type = "service_account", client_email = "sa@example.test", private_key = KeySentinel });

    // Builds the credential JSON from fields; a value that is already JSON (true, "text") is passed through as written.
    private static string Json(params (string Name, string RawValue)[] fields) =>
        "{ " + string.Join(", ", fields.Select(f => $"\"{f.Name}\": {f.RawValue}")) + " }";

    private static (string, string)[] Base(params (string, string)[] extra) =>
    [
        ("ServiceAccountJson", JsonSerializer.Serialize(KeyJson)),
        ("BillingProjectId", "\"proj-1\""),
        ("BillingDatasetId", "\"dataset\""),
        ("BillingTableId", "\"table\""),
        .. extra,
    ];

    private static GeminiCredentialCheckResult Check(params (string, string)[] extra) => GeminiCredentialCheck.Check(Json(Base(extra)));

    private static void AssertNeverEchoes(GeminiCredentialCheckResult result)
    {
        Assert.DoesNotContain(KeySentinel, result.Error ?? string.Empty);
        Assert.All(result.Warnings, w => Assert.DoesNotContain(KeySentinel, w));
    }

    [Fact]
    public void ABillingOnlyCredential_IsValid_WithNoWarnings()
    {
        var result = Check();

        Assert.True(result.IsValid);
        Assert.Empty(result.Warnings);
        Assert.Equal("proj-1", result.Credential!.BillingProjectId);
        Assert.False(result.Credential.PromptCapture);
        Assert.Equal("global", result.Credential.DiscoveryEngineLocation);
    }

    [Fact]
    public void AFullTurnCredential_IsValid_AndPromptCaptureOnIsAnnounced()
    {
        var result = Check(("DiscoveryEngineProjectId", "\"proj-1\""), ("DiscoveryEngineLocation", "\"us\""), ("AppId", "\"app_1-2\""), ("PromptCapture", "true"));

        Assert.True(result.IsValid);
        Assert.True(result.Credential!.PromptCapture);
        Assert.True(result.Credential.HasTurnSettings);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("PromptCapture is ON", warning);
        Assert.Contains("Test tenants only", warning);
    }

    [Fact]
    public void PromptCaptureAsText_IsRefused_NamingTheFix()
    {
        var result = Check(("PromptCapture", "\"true\""));

        Assert.False(result.IsValid);
        Assert.Contains("PromptCapture must be true or false without quotes", result.Error);
        AssertNeverEchoes(result);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("[]")]
    public void PromptCaptureThatIsNotABoolean_IsRefused(string raw) =>
        Assert.Contains("PromptCapture must be true or false", Check(("PromptCapture", raw)).Error);

    [Theory]
    [InlineData("ServiceAccountJson")]
    [InlineData("BillingProjectId")]
    [InlineData("BillingDatasetId")]
    [InlineData("BillingTableId")]
    public void AMissingRequiredField_IsRefused_ByName(string name)
    {
        var fields = Base().Where(f => f.Item1 != name).ToArray();

        var result = GeminiCredentialCheck.Check(Json(fields));

        Assert.Equal($"The Gemini Enterprise credential is missing {name}.", result.Error);
    }

    [Fact]
    public void ABlankRequiredField_IsRefused()
    {
        var fields = Base().Select(f => f.Item1 == "BillingTableId" ? (f.Item1, "\"  \"") : f).ToArray();

        Assert.Equal("BillingTableId is empty.", GeminiCredentialCheck.Check(Json(fields)).Error);
    }

    [Fact]
    public void ARequiredFieldOfTheWrongType_IsRefused()
    {
        var fields = Base().Select(f => f.Item1 == "BillingProjectId" ? (f.Item1, "42") : f).ToArray();

        Assert.Equal("BillingProjectId must be text in quotes.", GeminiCredentialCheck.Check(Json(fields)).Error);
    }

    [Fact]
    public void AServiceAccountKeyThatIsANestedObject_IsRefused_NamingGetContent()
    {
        // What ConvertTo-Json gives when the key file was read with ConvertFrom-Json instead of Get-Content -Raw.
        var fields = Base().Select(f => f.Item1 == "ServiceAccountJson" ? (f.Item1, KeyJson) : f).ToArray();

        var result = GeminiCredentialCheck.Check(Json(fields));

        Assert.Contains("Get-Content -Raw", result.Error);
        AssertNeverEchoes(result);
    }

    [Fact]
    public void AServiceAccountKeyThatIsAPath_IsRefused_WithoutEchoingIt()
    {
        var fields = Base().Select(f => f.Item1 == "ServiceAccountJson" ? (f.Item1, "\"C:\\\\keys\\\\sa-SECRET-PATH.json\"") : f).ToArray();

        var result = GeminiCredentialCheck.Check(Json(fields));

        Assert.Contains("not its path", result.Error);
        Assert.DoesNotContain("SECRET-PATH", result.Error);
    }

    [Fact]
    public void BrokenJson_IsRefused_WithALineAndColumn_NotTheContent()
    {
        var result = GeminiCredentialCheck.Check("{\n  \"BillingProjectId\": \"proj-1\"\n  \"BillingDatasetId\": \"" + KeySentinel + "\"\n}");

        Assert.Contains("not valid JSON", result.Error);
        Assert.Matches(@"near line \d+, column \d+", result.Error);
        AssertNeverEchoes(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void AnEmptyFile_IsRefused(string? json) => Assert.Contains("empty", GeminiCredentialCheck.Check(json).Error);

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    public void JsonThatIsNotAnObject_IsRefused(string json) => Assert.Contains("must be a JSON object", GeminiCredentialCheck.Check(json).Error);

    [Fact]
    public void AnUnknownField_IsAWarning_NotAnError()
    {
        var result = Check(("PromptCaputre", "true"));

        Assert.True(result.IsValid);
        Assert.False(result.Credential!.PromptCapture);   // the misspelt field did nothing, which is what the warning is for
        Assert.Contains("'PromptCaputre' is not one Meterist reads", Assert.Single(result.Warnings));
    }

    [Fact]
    public void ALongUnknownFieldName_IsCutOff()
    {
        var result = Check((new string('x', 100), "1"));

        Assert.Contains(new string('x', 40) + "...", Assert.Single(result.Warnings));
        Assert.DoesNotContain(new string('x', 41), Assert.Single(result.Warnings));
    }

    [Theory]
    [InlineData("US")]
    [InlineData("us-central1")]
    [InlineData("")]
    public void AnOddLocation_IsAWarning(string location)
    {
        var result = Check(("DiscoveryEngineLocation", $"\"{location}\""));

        Assert.True(result.IsValid);
        Assert.Contains("DiscoveryEngineLocation is not global, us or eu", Assert.Single(result.Warnings));
    }

    [Fact]
    public void ANullLocationOrUserStore_IsRefused_BecauseTheyHaveDefaults()
    {
        Assert.Contains("DiscoveryEngineLocation must be text", Check(("DiscoveryEngineLocation", "null")).Error);
        Assert.Contains("UserStoreId must be text", Check(("UserStoreId", "null")).Error);
    }

    [Fact]
    public void ANullProjectOrApp_IsFine()
    {
        var result = Check(("DiscoveryEngineProjectId", "null"), ("AppId", "null"));

        Assert.True(result.IsValid);
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData("AppId", "has space")]
    [InlineData("AppId", "../escape")]
    [InlineData("DiscoveryEngineProjectId", "proj/1")]
    public void AnIdWithACharacterGoogleDoesNotAllow_IsRefused_NamingTheSetting(string setting, string value)
    {
        var result = Check(("DiscoveryEngineProjectId", "\"proj-1\""), (setting, $"\"{value}\""));

        Assert.Contains($"{setting} is not a Google Cloud id", result.Error);
        Assert.DoesNotContain(value, result.Error);
    }

    [Fact]
    public void AnAppWithoutAProject_IsAWarning()
    {
        var result = Check(("AppId", "\"app-1\""));

        Assert.True(result.IsValid);
        Assert.Contains("AppId is set but DiscoveryEngineProjectId is not", Assert.Single(result.Warnings));
    }

    [Fact]
    public void PromptCaptureWithoutTheTurnSettings_IsAWarning_ThatItDoesNothing()
    {
        var result = Check(("PromptCapture", "true"));

        Assert.Contains(result.Warnings, w => w.Contains("no turns are read and it has no effect"));
    }

    [Fact]
    public void WhatTheCheckAccepts_IsWhatTheReadersCanDeserialize()
    {
        var json = Json(Base(("DiscoveryEngineProjectId", "\"proj-1\""), ("AppId", "\"app-1\""), ("PromptCapture", "false"), ("UserStoreId", "\"store\"")));

        Assert.True(GeminiCredentialCheck.Check(json).IsValid);
        var viaReaders = JsonSerializer.Deserialize<GeminiCredential>(json)!;   // what the extractor and the loader do
        Assert.Equal("store", viaReaders.UserStoreId);
    }
}

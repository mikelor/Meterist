using System.Text.Json;
using Meterist.Vendors.GeminiEnterprise;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

public class GeminiTurnSettingsTests
{
    private const string BillingOnlyJson =
        """{ "ServiceAccountJson": "PRIVATE-KEY-MATERIAL", "BillingProjectId": "billing", "BillingDatasetId": "d", "BillingTableId": "t" }""";

    private const string WithRosterJson =
        """{ "ServiceAccountJson": "PRIVATE-KEY-MATERIAL", "BillingProjectId": "billing", "BillingDatasetId": "d", "BillingTableId": "t", "DiscoveryEngineProjectId": "proj-1" }""";

    private const string WithTurnSettingsJson =
        """{ "ServiceAccountJson": "PRIVATE-KEY-MATERIAL", "BillingProjectId": "billing", "BillingDatasetId": "d", "BillingTableId": "t", "DiscoveryEngineProjectId": "proj-1", "AppId": "app-1", "PromptCapture": true }""";

    [Fact]
    public void ACredentialStoredBeforeTurnCapture_StillReads_WithCaptureOff()
    {
        var credential = JsonSerializer.Deserialize<GeminiCredential>(BillingOnlyJson)!;

        Assert.Null(credential.AppId);
        Assert.False(credential.PromptCapture);
        Assert.False(credential.HasTurnSettings);
        Assert.Equal("billing", credential.BillingProjectId);
    }

    [Fact]
    public void ARosterOnlyCredential_HasLicenseSettingsButNoTurnSettings()
    {
        var credential = JsonSerializer.Deserialize<GeminiCredential>(WithRosterJson)!;

        Assert.True(credential.HasLicenseSettings);
        Assert.False(credential.HasTurnSettings);
        Assert.False(credential.PromptCapture);
    }

    [Fact]
    public void TheTurnSettings_AreReadFromTheCredential()
    {
        var credential = JsonSerializer.Deserialize<GeminiCredential>(WithTurnSettingsJson)!;

        Assert.True(credential.HasTurnSettings);
        Assert.Equal("app-1", credential.AppId);
        Assert.Equal("global", credential.DiscoveryEngineLocation);
        Assert.True(credential.PromptCapture);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnAppIdThatIsMissingOrBlank_MeansNoTurnSettings(string? appId)
    {
        var credential = new GeminiCredential
        {
            ServiceAccountJson = "x", BillingProjectId = "b", BillingDatasetId = "d", BillingTableId = "t",
            DiscoveryEngineProjectId = "proj-1", AppId = appId,
        };

        Assert.False(credential.HasTurnSettings);
    }

    [Fact]
    public void PromptCaptureOn_WithoutAnAppId_StillMeansNoTurnSettings()
    {
        var credential = JsonSerializer.Deserialize<GeminiCredential>(
            """{ "ServiceAccountJson": "x", "BillingProjectId": "b", "BillingDatasetId": "d", "BillingTableId": "t", "DiscoveryEngineProjectId": "proj-1", "PromptCapture": true }""")!;

        Assert.True(credential.PromptCapture);
        Assert.False(credential.HasTurnSettings);
    }

    [Fact]
    public void TurnSettings_NeedTheProjectThatOwnsTheApp()
    {
        var credential = new GeminiCredential
        {
            ServiceAccountJson = "x", BillingProjectId = "b", BillingDatasetId = "d", BillingTableId = "t", AppId = "app-1",
        };

        Assert.False(credential.HasTurnSettings);
    }

    [Theory]
    [InlineData("proj-1")]
    [InlineData("my_app.v2")]
    [InlineData("gemini-enterprise_1234567890123")]
    public void RequireSafe_AcceptsOrdinaryGoogleCloudIds(string id) =>
        Assert.Equal(id, GeminiIdentifiers.RequireSafe(id, "AppId"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-leading-dash")]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("a\"b")]
    [InlineData("a b\" OR \"1\"=\"1")]
    [InlineData("app?x=1")]
    [InlineData("abc\n")]
    [InlineData("abc\r\n")]
    [InlineData("\u0661abc")]
    [InlineData("abc\u0661")]
    public void RequireSafe_RefusesAnythingThatCouldChangeAUrlPathOrAFilter(string? id)
    {
        var error = Assert.Throws<InvalidOperationException>(() => GeminiIdentifiers.RequireSafe(id, "AppId"));

        Assert.Contains("AppId", error.Message);
        if (!string.IsNullOrWhiteSpace(id))
        {
            Assert.DoesNotContain(id, error.Message);
        }
    }
}

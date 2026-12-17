using Meterist.Vendors;
using Meterist.Vendors.GeminiEnterprise;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

/// <summary>
/// The read-only GET of a Gemini Enterprise app's observability settings, and the warnings built from it. Bodies are invented; the
/// field names (<c>observabilityConfig</c>, <c>observabilityEnabled</c>, <c>sensitiveLoggingEnabled</c>) are the ones Google's PATCH
/// documentation uses. That a GET returns them is unconfirmed. Not yet run against a live project.
/// </summary>
public class GeminiEngineSettingsTests
{
    private const string Path = "/v1alpha/projects/proj-1/locations/global/collections/default_collection/engines/app-1";
    private const string NameSentinel = "SENTINEL-ENGINE-DISPLAY-NAME";

    private static GeminiCredential Credential(string? app = "app-1", string? project = "proj-1", string location = "global", bool capture = false) => new()
    {
        ServiceAccountJson = "{}",
        BillingProjectId = "billing",
        BillingDatasetId = "d",
        BillingTableId = "t",
        DiscoveryEngineProjectId = project,
        DiscoveryEngineLocation = location,
        AppId = app,
        PromptCapture = capture,
    };

    private static HttpGeminiEngineSettingsRepository Repository(WireMockServer server, ILogger<HttpGeminiEngineSettingsRepository>? logger = null) =>
        new(new HttpClient { BaseAddress = new Uri(server.Url + "/") }, new FakeToken(), logger ?? new ListLogger());

    private static void Respond(WireMockServer server, string body) =>
        server.Given(Request.Create().WithPath(Path).UsingGet()).RespondWith(
            Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body));

    private static string Engine(string? config) =>
        $$"""{ "name": "projects/1/locations/global/collections/default_collection/engines/app-1", "displayName": "{{NameSentinel}}"{{(config is null ? "" : $", \"observabilityConfig\": {config}")}} }""";

    [Theory]
    [InlineData("""{ "observabilityEnabled": true, "sensitiveLoggingEnabled": true }""", ObservabilitySetting.Enabled, ObservabilitySetting.Enabled)]
    [InlineData("""{ "observabilityEnabled": true }""", ObservabilitySetting.Enabled, ObservabilitySetting.Disabled)]   // protobuf JSON leaves out false
    [InlineData("""{ "observabilityEnabled": true, "sensitiveLoggingEnabled": false }""", ObservabilitySetting.Enabled, ObservabilitySetting.Disabled)]
    [InlineData("""{ "observabilityEnabled": false, "sensitiveLoggingEnabled": true }""", ObservabilitySetting.Disabled, ObservabilitySetting.Disabled)]   // the vendor ignores it when observability is off
    [InlineData("""{ }""", ObservabilitySetting.Disabled, ObservabilitySetting.Disabled)]
    [InlineData("""{ "observabilityEnabled": "yes", "sensitiveLoggingEnabled": 1 }""", ObservabilitySetting.Unknown, ObservabilitySetting.Unknown)]
    public async Task Get_ReadsTheTwoFlags(string config, ObservabilitySetting observability, ObservabilitySetting content)
    {
        using var server = WireMockServer.Start();
        Respond(server, Engine(config));

        var state = await Repository(server).GetObservabilityAsync(Credential(), TestContext.Current.CancellationToken);

        Assert.Equal((observability, content), (state.Observability, state.ContentLogging));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("\"text\"")]
    public async Task Get_AnEngineThatReportsNoSettings_IsUnknown_NotOff(string? config)
    {
        using var server = WireMockServer.Start();
        Respond(server, Engine(config));

        var state = await Repository(server).GetObservabilityAsync(Credential(), TestContext.Current.CancellationToken);

        Assert.Equal((ObservabilitySetting.Unknown, ObservabilitySetting.Unknown), (state.Observability, state.ContentLogging));
    }

    [Fact]
    public async Task Get_SendsOneBearerGet_AndNothingElse()
    {
        using var server = WireMockServer.Start();
        Respond(server, Engine("""{ "observabilityEnabled": true }"""));

        await Repository(server).GetObservabilityAsync(Credential(), TestContext.Current.CancellationToken);

        var request = Assert.Single(server.LogEntries).RequestMessage!;
        Assert.Equal("GET", request.Method);
        Assert.Equal("Bearer fake-token", request.Headers!["Authorization"].Single());
        Assert.Null(request.Body);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task TheRegisteredClient_RefusesAnythingButAGet_BeforeAnyNetworkCall(string method)
    {
        // The real registration, with a handler standing in for the network that records what reaches it.
        var recorder = new RecordingHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGeminiEngineSettingsHttpClient();
        services.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = recorder));
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IGeminiEngineSettingsRepository));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "https://discoveryengine.googleapis.com/x"), TestContext.Current.CancellationToken));

        Assert.Contains("read-only", error.Message);
        Assert.Empty(recorder.Requests);

        using var ok = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://discoveryengine.googleapis.com/x"), TestContext.Current.CancellationToken);
        Assert.Single(recorder.Requests);
    }

    [Theory]
    [InlineData("global", "https://discoveryengine.googleapis.com/v1alpha/projects/proj-1/")]
    [InlineData("us", "https://us-discoveryengine.googleapis.com/v1alpha/projects/proj-1/")]
    [InlineData("eu", "https://eu-discoveryengine.googleapis.com/v1alpha/projects/proj-1/")]
    public async Task TheRegisteredRepository_PicksTheHostFromTheLocation_AndSendsOneGet(string location, string expectedPrefix)
    {
        var recorder = new RecordingHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGeminiEngineSettingsHttpClient();
        services.AddSingleton<IGeminiAccessTokenProvider>(new FakeToken());
        services.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = recorder));
        using var provider = services.BuildServiceProvider();

        var state = await provider.GetRequiredService<IGeminiEngineSettingsRepository>()
            .GetObservabilityAsync(Credential(location: location), TestContext.Current.CancellationToken);

        Assert.Equal(ObservabilitySetting.Enabled, state.Observability);
        var request = Assert.Single(recorder.Requests);
        Assert.StartsWith(expectedPrefix, request.Uri);
        Assert.EndsWith("/collections/default_collection/engines/app-1", request.Uri);
        Assert.Equal(HttpMethod.Get, request.Method);
    }

    [Fact]
    public async Task Get_ANullOrEmptyBody_IsRefusedWithTheSanitisedMessage()
    {
        Assert.Throws<InvalidOperationException>(() => HttpGeminiEngineSettingsRepository.Parse(string.Empty));
        Assert.Throws<InvalidOperationException>(() => HttpGeminiEngineSettingsRepository.Parse(null!));
        await Task.CompletedTask;
    }

    [Fact]
    public void WithNoBaseAddress_TheHostComesFromTheLocation_AsForTheLicenceRoster()
    {
        Assert.Equal("https://discoveryengine.googleapis.com/", HttpGeminiUserLicenseRepository.HostFor("global"));
        Assert.Equal("https://us-discoveryengine.googleapis.com/", HttpGeminiUserLicenseRepository.HostFor("us"));
    }

    [Fact]
    public async Task Get_NeverCopiesAnythingElseFromTheEngine()
    {
        using var server = WireMockServer.Start();
        Respond(server, Engine("""{ "observabilityEnabled": true }"""));
        var logger = new ListLogger();

        var state = await Repository(server, logger).GetObservabilityAsync(Credential(), TestContext.Current.CancellationToken);

        Assert.DoesNotContain(NameSentinel, state.ToString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(["ContentLogging", "Observability"], typeof(EngineObservabilityState).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.NotEmpty(logger.Lines);
        foreach (var line in logger.Lines)
        {
            Assert.DoesNotContain(NameSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain("app-1", line, StringComparison.Ordinal);
            Assert.DoesNotContain("fake-token", line, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("")]
    public async Task Get_ABodyThatIsNotAnEngine_IsRefused_WithoutEchoingIt(string body)
    {
        using var server = WireMockServer.Start();
        Respond(server, body);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).GetObservabilityAsync(Credential(), TestContext.Current.CancellationToken));

        Assert.Contains("not a valid engine", error.Message);
        Assert.Null(error.InnerException);
        if (body.Length > 0)
        {
            Assert.DoesNotContain(body, error.Message);
        }
    }

    [Theory]
    [InlineData(401, "viewer role")]
    [InlineData(403, "viewer role")]
    [InlineData(404, "AppId")]
    [InlineData(400, "DiscoveryEngineLocation")]
    public async Task Get_AnErrorStatus_SaysWhatToCheck(int status, string expected)
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath(Path).UsingGet()).RespondWith(Response.Create().WithStatusCode(status).WithBody("SENTINEL-ERROR-BODY"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).GetObservabilityAsync(Credential(), TestContext.Current.CancellationToken));

        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("SENTINEL-ERROR-BODY", error.Message);
    }

    [Fact]
    public async Task Get_AServerError_Throws()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath(Path).UsingGet()).RespondWith(Response.Create().WithStatusCode(500));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Repository(server).GetObservabilityAsync(Credential(), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(null, "proj-1")]
    [InlineData("app-1", null)]
    [InlineData("", "proj-1")]
    public async Task Get_WithoutTheTurnSettings_SaysItIsNotSetUp_AndSendsNothing(string? app, string? project)
    {
        using var server = WireMockServer.Start();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).GetObservabilityAsync(Credential(app: app, project: project), TestContext.Current.CancellationToken));

        Assert.Contains("not set up", error.Message);
        Assert.Empty(server.LogEntries);
    }

    [Theory]
    [InlineData("app/x", "proj-1", "global")]
    [InlineData("app-1", "p?q", "global")]
    [InlineData("app-1", "proj-1", "gl/obal")]
    [InlineData("app\n", "proj-1", "global")]
    public async Task Get_AnIdThatCouldChangeTheUrl_IsRefusedBeforeAnyRequest(string app, string project, string location)
    {
        using var server = WireMockServer.Start();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Repository(server).GetObservabilityAsync(Credential(app: app, project: project, location: location), TestContext.Current.CancellationToken));

        Assert.Empty(server.LogEntries);
    }

    // ---- the warnings ----

    private static EngineObservabilityState State(ObservabilitySetting observability, ObservabilitySetting content) =>
        new() { Observability = observability, ContentLogging = content };

    [Fact]
    public void Warnings_ObservabilityOff_SaysNoTurnsCanBeRead_AndThatMeteristNeverChangesTheApp()
    {
        var warnings = TurnCaptureWarnings.FromSettings(State(ObservabilitySetting.Disabled, ObservabilitySetting.Disabled), promptCapture: true);

        var warning = Assert.Single(warnings);   // no second warning about content logging: it cannot be on
        Assert.Contains("Observability is off", warning);
        Assert.Contains("never changes the app", warning);
    }

    [Fact]
    public void Warnings_ObservabilityUnknown_SaysItCouldNotBeTold()
    {
        var warnings = TurnCaptureWarnings.FromSettings(State(ObservabilitySetting.Unknown, ObservabilitySetting.Unknown), promptCapture: false);

        Assert.Contains("Could not tell whether observability is on", Assert.Single(warnings));
    }

    [Theory]
    [InlineData(ObservabilitySetting.Disabled, "appears to be off")]
    [InlineData(ObservabilitySetting.Unknown, "could not be read whether content logging is on")]
    public void Warnings_CaptureOnWithoutContentLogging_Warns(ObservabilitySetting content, string expected)
    {
        var warnings = TurnCaptureWarnings.FromSettings(State(ObservabilitySetting.Enabled, content), promptCapture: true);

        Assert.Contains(expected, Assert.Single(warnings));
    }

    [Fact]
    public void Warnings_AllOn_OrCaptureOffWithObservabilityOn_AreEmpty()
    {
        Assert.Empty(TurnCaptureWarnings.FromSettings(State(ObservabilitySetting.Enabled, ObservabilitySetting.Enabled), promptCapture: true));
        Assert.Empty(TurnCaptureWarnings.FromSettings(State(ObservabilitySetting.Enabled, ObservabilitySetting.Disabled), promptCapture: false));
    }

    [Fact]
    public void Warnings_ElidedPrompts_AreCounted_AndNullWhenThereAreNone()
    {
        Assert.Null(TurnCaptureWarnings.FromElidedPrompts(0));
        Assert.Contains("3 turn(s)", TurnCaptureWarnings.FromElidedPrompts(3));
        Assert.Contains("likely means", TurnCaptureWarnings.FromElidedPrompts(3));
    }

    [Fact]
    public void Warnings_NameNoUserPromptOrId()
    {
        var all = new List<string?>
        {
            TurnCaptureWarnings.SettingsUnreadable,
            TurnCaptureWarnings.FromElidedPrompts(2),
        };
        foreach (var observability in Enum.GetValues<ObservabilitySetting>())
        {
            foreach (var content in Enum.GetValues<ObservabilitySetting>())
            {
                all.AddRange(TurnCaptureWarnings.FromSettings(State(observability, content), promptCapture: true));
            }
        }

        Assert.All(all, line =>
        {
            Assert.DoesNotContain("@", line, StringComparison.Ordinal);
            Assert.DoesNotContain("app-1", line, StringComparison.Ordinal);
            Assert.DoesNotContain("proj-1", line, StringComparison.Ordinal);
        });
    }

    private static string FindSource(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = System.IO.Path.Combine(directory.FullName, "src", "Meterist.Vendors", "GeminiEnterprise", file);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(file);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString()));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{ "observabilityConfig": { "observabilityEnabled": true } }""", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class FakeToken : IGeminiAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(GeminiCredential credential, CancellationToken cancellationToken = default) =>
            Task.FromResult("fake-token");
    }

    private sealed class ListLogger : ILogger<HttpGeminiEngineSettingsRepository>
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines => _lines;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Add(formatter(state, exception));
    }
}

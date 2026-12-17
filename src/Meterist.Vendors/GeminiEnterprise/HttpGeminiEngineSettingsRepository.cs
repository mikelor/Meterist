using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Meterist.Core.Http;
using Microsoft.Extensions.Logging;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// Real <see cref="IGeminiEngineSettingsRepository"/>: a single <b>GET</b> of the Discovery Engine v1alpha Engine,
/// <c>/v1alpha/projects/{project}/locations/{location}/collections/default_collection/engines/{app}</c>, reading only
/// <c>observabilityConfig.observabilityEnabled</c> and <c>observabilityConfig.sensitiveLoggingEnabled</c>. It never sends anything
/// other than that GET: no PATCH, no write of any kind, and nothing in a client's project changes. Google's pages show the PATCH that
/// turns observability on; that a GET returns the field is unconfirmed, so a response without <c>observabilityConfig</c> is reported
/// as <see cref="ObservabilitySetting.Unknown"/>, not as off. Not yet run against a live project.
/// <para>
/// Protobuf JSON leaves out a false boolean, so inside a present <c>observabilityConfig</c> a missing flag means off. Nothing else in
/// the engine (its name, its data stores) is read, and nothing from a body or an error response reaches a log line or an exception.
/// </para>
/// </summary>
public sealed class HttpGeminiEngineSettingsRepository : IGeminiEngineSettingsRepository
{
    private readonly HttpClient _client;
    private readonly IGeminiAccessTokenProvider _tokens;
    private readonly ILogger<HttpGeminiEngineSettingsRepository> _logger;

    public HttpGeminiEngineSettingsRepository(
        HttpClient client, IGeminiAccessTokenProvider tokens, ILogger<HttpGeminiEngineSettingsRepository> logger)
    {
        _client = client;
        _tokens = tokens;
        _logger = logger;
    }

    public async Task<EngineObservabilityState> GetObservabilityAsync(
        GeminiCredential credential, CancellationToken cancellationToken = default)
    {
        if (!credential.HasTurnSettings)
        {
            throw new InvalidOperationException(
                "The Gemini credential has no DiscoveryEngineProjectId and AppId, so turn capture is not set up (see the user guide).");
        }

        var project = GeminiIdentifiers.RequireSafe(credential.DiscoveryEngineProjectId, nameof(GeminiCredential.DiscoveryEngineProjectId));
        var location = GeminiIdentifiers.RequireSafe(credential.DiscoveryEngineLocation, nameof(GeminiCredential.DiscoveryEngineLocation));
        var app = GeminiIdentifiers.RequireSafe(credential.AppId, nameof(GeminiCredential.AppId));

        var path = $"v1alpha/projects/{project}/locations/{location}/collections/default_collection/engines/{app}";
        var baseAddress = _client.BaseAddress ?? new Uri(HttpGeminiUserLicenseRepository.HostFor(location));
        var token = await _tokens.GetAccessTokenAsync(credential, cancellationToken).ConfigureAwait(false);

        // The only request this class can send. There is deliberately no other HTTP method anywhere in it.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.MarkSensitive();

        _logger.LogDebug("Reading the Gemini Enterprise app's observability settings.");

        using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        ThrowIfNotSuccess(response);

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return Parse(body);
    }

    /// <summary>Reads the two flags out of an Engine body. Throws, without echoing the body, when it is not a JSON object.</summary>
    public static EngineObservabilityState Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new InvalidOperationException("The Discovery Engine response was not a valid engine; cannot read its observability settings.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Not an object.");
            }

            if (!root.TryGetProperty("observabilityConfig", out var config) || config.ValueKind != JsonValueKind.Object)
            {
                // Either the engine was never configured or a GET does not return the field: not the same as off.
                return new EngineObservabilityState { Observability = ObservabilitySetting.Unknown, ContentLogging = ObservabilitySetting.Unknown };
            }

            var observability = Flag(config, "observabilityEnabled");
            var content = Flag(config, "sensitiveLoggingEnabled");

            // The vendor ignores the other flags when observability is off, so content cannot be logged then.
            return new EngineObservabilityState
            {
                Observability = observability,
                ContentLogging = observability == ObservabilitySetting.Disabled ? ObservabilitySetting.Disabled : content,
            };
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The Discovery Engine response was not a valid engine; cannot read its observability settings.");
        }
    }

    // Protobuf JSON omits false, so a flag that is not there is off; one that is there but not a boolean cannot be read.
    private static ObservabilitySetting Flag(JsonElement config, string name)
    {
        if (!config.TryGetProperty(name, out var value))
        {
            return ObservabilitySetting.Disabled;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => ObservabilitySetting.Enabled,
            JsonValueKind.False => ObservabilitySetting.Disabled,
            _ => ObservabilitySetting.Unknown,
        };
    }

    private static void ThrowIfNotSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                $"The Discovery Engine read returned {(int)response.StatusCode}. The service account needs to be able to read the app "
                + "(a Discovery Engine viewer role; the exact role is unconfirmed), and the Discovery Engine API must be enabled there.");
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            throw new InvalidOperationException(
                $"The Discovery Engine read returned {(int)response.StatusCode}. Check DiscoveryEngineProjectId, DiscoveryEngineLocation "
                + "and AppId in the credential.");
        }

        response.EnsureSuccessStatusCode();
    }
}

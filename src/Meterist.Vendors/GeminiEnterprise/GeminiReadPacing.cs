using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// How a paged Google read keeps inside the service's request quota. Cloud Logging, in particular, limits reads per minute per
/// project, and a 30-day window of a sparsely logged app is many small pages, so an unpaced loop of page requests hits HTTP 429
/// (seen on the first live pull). Requests are spaced <see cref="MinInterval"/> apart, and a 429 is waited out for as long as the
/// response says (<c>Retry-After</c>) or <see cref="DefaultRetryDelay"/> and then tried again, up to <see cref="MaxQuotaRetries"/>
/// times for one page. The quota figures are Google's published defaults as remembered, not read from a live project.
/// </summary>
public sealed record GeminiReadPacing
{
    /// <summary>The least time between the starts of two requests of one read.</summary>
    public TimeSpan MinInterval { get; init; }

    /// <summary>How long to wait after a 429 that names no time. Quotas are per minute, so a little over one.</summary>
    public TimeSpan DefaultRetryDelay { get; init; } = TimeSpan.FromSeconds(65);

    /// <summary>The longest single wait, whatever <c>Retry-After</c> asks for, so a bad header cannot stall a pull for hours.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How many times one page is tried again after a 429 before the read gives up.</summary>
    public int MaxQuotaRetries { get; init; } = 5;

    /// <summary>The wait itself; replaced in tests so they do not sleep.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = static (time, token) => Task.Delay(time, token);

    /// <summary>Cloud Logging: about 60 reads a minute per project by default, so one request every 1.5 seconds.</summary>
    public static GeminiReadPacing ForAuditLog => new() { MinInterval = TimeSpan.FromSeconds(1.5) };

    /// <summary>
    /// Cloud Trace: its read quota is not published here. At half a second a live 30-day pull hit 429 about every 20 to 30 pages, so the
    /// gap is wider, and the same 429 handling stays as the backstop.
    /// </summary>
    public static GeminiReadPacing ForTraces => new() { MinInterval = TimeSpan.FromSeconds(2) };

    /// <summary>No spacing and no real waiting, for tests that are not about pacing.</summary>
    public static GeminiReadPacing None => new() { Delay = static (_, _) => Task.CompletedTask };
}

/// <summary>
/// Sends the pages of one read under a <see cref="GeminiReadPacing"/>. One instance per read: it remembers when the last request
/// started. Its log lines carry only the service name, the page number and a number of seconds.
/// </summary>
internal sealed class PacedPageSender
{
    private readonly HttpClient _client;
    private readonly GeminiReadPacing _pacing;
    private readonly ILogger _logger;
    private readonly string _service;
    private long? _lastStart;

    public PacedPageSender(HttpClient client, GeminiReadPacing pacing, ILogger logger, string service)
    {
        _client = client;
        _pacing = pacing;
        _logger = logger;
        _service = service;
    }

    /// <summary>
    /// Sends one page, building a fresh request for each try. Returns the response of the first try that is not a 429, or the last
    /// 429 once the retries are used up (the caller turns that into its error). The caller disposes the response.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> createRequest, int page, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            await WaitForTurnAsync(cancellationToken).ConfigureAwait(false);

            HttpResponseMessage response;
            using (var request = createRequest())
            {
                _lastStart = System.Diagnostics.Stopwatch.GetTimestamp();
                response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= _pacing.MaxQuotaRetries)
            {
                return response;
            }

            var wait = RetryDelay(response.Headers.RetryAfter);
            response.Dispose();

            _logger.LogWarning(
                "The {Service} read quota was reached on page {Page}; waiting {Seconds} s before trying that page again (try {Attempt} of {Max}).",
                _service, page, (int)Math.Ceiling(wait.TotalSeconds), attempt + 1, _pacing.MaxQuotaRetries);

            await _pacing.Delay(wait, cancellationToken).ConfigureAwait(false);
            _lastStart = null;
        }
    }

    private async Task WaitForTurnAsync(CancellationToken cancellationToken)
    {
        if (_lastStart is not { } last || _pacing.MinInterval <= TimeSpan.Zero)
        {
            return;
        }

        var remaining = _pacing.MinInterval - System.Diagnostics.Stopwatch.GetElapsedTime(last);
        if (remaining > TimeSpan.Zero)
        {
            await _pacing.Delay(remaining, cancellationToken).ConfigureAwait(false);
        }
    }

    private TimeSpan RetryDelay(RetryConditionHeaderValue? retryAfter)
    {
        var asked = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);

        // A missing, zero or negative time is not a time to wait; an enormous one is capped.
        var wait = asked is { } value && value > TimeSpan.Zero ? value : _pacing.DefaultRetryDelay;
        return wait > _pacing.MaxRetryDelay ? _pacing.MaxRetryDelay : wait;
    }
}

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// Refuses to send anything but a GET (or HEAD). Put in front of a client that must only ever read, so that a write cannot be sent
/// from it even by a later change to the code that uses it: the refusal happens before any network call.
/// </summary>
public sealed class GetOnlyHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
        {
            throw new InvalidOperationException("This client is read-only: it refuses to send anything but a GET.");
        }

        return base.SendAsync(request, cancellationToken);
    }
}

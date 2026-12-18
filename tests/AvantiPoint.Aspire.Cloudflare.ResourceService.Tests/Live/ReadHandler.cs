namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests.Live;

internal sealed class ReadHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(send(request));
    }
}

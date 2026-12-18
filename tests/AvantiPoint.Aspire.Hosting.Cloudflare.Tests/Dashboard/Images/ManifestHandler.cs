using System.Net;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Images;

internal sealed class ManifestHandler(Func<string, HttpResponseMessage> get) : HttpMessageHandler
{
    public List<string> Paths { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        if (request.Method != HttpMethod.Get || uri.GetLeftPart(UriPartial.Authority) != "https://mcr.microsoft.com" ||
            request.Headers.Authorization is not null)
        {
            throw new InvalidOperationException("Registry requests must use anonymous HTTPS GETs to Microsoft.");
        }

        Paths.Add(uri.AbsolutePath);
        return Task.FromResult(get(uri.AbsolutePath));
    }
}

using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Images;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Images;

public class DashboardImageResolverTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public void Dotnet_hosts_follow_the_AppHost_package_even_when_Hosting_is_also_available()
    {
        var assembly = DashboardImageResolver.ResolveAppHostAssembly(Assembly.Load);
        Assert.Equal("Aspire.Hosting.AppHost", assembly.GetName().Name);
    }

    [Fact]
    public void Hosts_without_the_AppHost_package_use_the_SDK_hosting_assembly()
    {
        var assembly = DashboardImageResolver.ResolveAppHostAssembly(_ => throw new FileNotFoundException());
        Assert.Equal("Aspire.Hosting", assembly.GetName().Name);
        Assert.Throws<FileLoadException>(() =>
            DashboardImageResolver.ResolveAppHostAssembly(_ => throw new FileLoadException()));
    }

    [Fact]
    public async Task Default_uses_the_consuming_Aspire_package_and_pins_the_manifest()
    {
        using var handler = new ManifestHandler(_ => Index());
        using var client = new HttpClient(handler);
        var image = await new DashboardImageResolver(client).ResolveAsync(null, Cancellation);

        Assert.Equal(["/v2/aspire/dashboard/manifests/17.0.2"], handler.Paths);
        Assert.Equal("17.0.2", image.Version);
        Assert.Null(image.Warning);
        Assert.Matches(@"^mcr\.microsoft\.com/aspire/dashboard:17\.0\.2@sha256:[a-f0-9]{64}$", image.Reference);
    }

    [Fact]
    public async Task Unpublished_AppHost_patch_can_use_only_its_own_stable_servicing_line_with_warning()
    {
        using var handler = new ManifestHandler(path => path switch
        {
            "/v2/aspire/dashboard/tags/list" => Tags("17.0", "18.0.0", "17.0.2-preview.1", "17.0.1", "17.0.0"),
            "/v2/aspire/dashboard/manifests/17.0.1" => Index(),
            _ => new(HttpStatusCode.NotFound)
        });
        using var client = new HttpClient(handler);
        var image = await new DashboardImageResolver(client).ResolveAsync(null, Cancellation);

        Assert.Equal("17.0.1", image.Version);
        Assert.Contains("17.0.2", image.Warning);
        Assert.Contains("17.0.1", image.Warning);
    }

    [Fact]
    public async Task An_explicit_release_never_rolls_forward_or_back()
    {
        using var handler = new ManifestHandler(_ => new(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DashboardImageResolver(client).ResolveAsync("17.0.2", Cancellation));
        Assert.Contains("17.0.2", error.Message);
        Assert.Equal(["/v2/aspire/dashboard/manifests/17.0.2", "/v2/dotnet/aspire-dashboard/manifests/17.0.2"], handler.Paths);
    }

    [Fact]
    public async Task Historical_versions_use_the_previous_registry_when_necessary()
    {
        using var handler = new ManifestHandler(path => path.StartsWith("/v2/dotnet/", StringComparison.Ordinal)
            ? Index() : new(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);
        var resolver = new DashboardImageResolver(client);
        var image = await resolver.ResolveAsync("13.6.0", Cancellation);

        Assert.StartsWith("mcr.microsoft.com/dotnet/aspire-dashboard:13.6.0@", image.Reference);
        Assert.Null(image.Warning);
    }

    [Fact]
    public async Task Resolving_again_detects_stable_upgrades_and_ignores_moving_aliases_and_preview_tags()
    {
        var patch = "17.0.9";
        using var handler = new ManifestHandler(path => path.EndsWith("/tags/list", StringComparison.Ordinal)
            ? Tags("latest", "17.0", "17.0.9", "18.0.0-preview.1", "17.0.99-amd64", patch)
            : Index(patch: patch));
        using var client = new HttpClient(handler);
        var resolver = new DashboardImageResolver(client);
        var first = await resolver.ResolveAsync("latest-stable", Cancellation);
        patch = "17.0.10";
        var second = await resolver.ResolveAsync("latest-stable", Cancellation);

        Assert.Equal("17.0.9", first.Version);
        Assert.Equal(patch, second.Version);
        Assert.NotEqual(first.Digest, second.Digest);
    }

    [Fact]
    public async Task Latest_stable_rejects_an_unverified_protocol()
    {
        using var handler = new ManifestHandler(_ => Tags("17.0.1", "18.0.0"));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DashboardImageResolver(client).ResolveAsync("latest-stable", Cancellation));
        Assert.Contains("18.0.0", error.Message);
    }

    [Theory]
    [InlineData("12.0.0")]
    [InlineData("18.0.0")]
    [InlineData("17.0.1-preview.1")]
    [InlineData("17.0")]
    [InlineData("17.0.1/../../other")]
    [InlineData("latest")]
    [InlineData("evil.example/dashboard:17.0.1")]
    public async Task Unverified_versions_and_repositories_are_rejected_before_IO(string input)
    {
        using var handler = new ManifestHandler(_ => Index());
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DashboardImageResolver(client).ResolveAsync(input, Cancellation));
        if (input.Contains('/', StringComparison.Ordinal)) Assert.DoesNotContain(input, error.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Paths);
    }

    [Theory]
    [InlineData("arm64", true)]
    [InlineData("amd64", false)]
    public async Task Wrong_platform_or_tampered_digest_fails_closed(string architecture, bool validDigest)
    {
        using var handler = new ManifestHandler(_ => Index(architecture, validDigest));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DashboardImageResolver(client).ResolveAsync("17.0.1", Cancellation));
        Assert.Single(handler.Paths);
    }

    [Fact]
    public async Task Unexpected_registry_redirect_cannot_select_another_image()
    {
        using var handler = new ManifestHandler(_ =>
        {
            var response = Index();
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.example/manifests/17.0.1");
            return response;
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DashboardImageResolver(client).ResolveAsync("17.0.1", Cancellation));
        Assert.Single(handler.Paths);
    }

    [Fact]
    public async Task Registry_outage_is_not_treated_as_a_missing_tag()
    {
        var attempts = 0;
        using var handler = new ManifestHandler(_ => ++attempts == 1 ? new(HttpStatusCode.TooManyRequests) : Index());
        using var client = new HttpClient(handler);
        await new DashboardImageResolver(client).ResolveAsync("17.0.1", Cancellation);
        Assert.Equal(2, handler.Paths.Count);
        Assert.Equal(handler.Paths[0], handler.Paths[1]);
    }

    [Fact]
    public async Task Cancellation_stops_a_registry_retry()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        using var handler = new ManifestHandler(_ =>
        {
            cancellation.Cancel();
            return new(HttpStatusCode.ServiceUnavailable);
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DashboardImageResolver(client).ResolveAsync("17.0.1", cancellation.Token));
        Assert.Single(handler.Paths);
    }

    private static HttpResponseMessage Tags(params string[] tags) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { tags })) };

    private static HttpResponseMessage Index(string architecture = "amd64", bool validDigest = true, string patch = "17.0.1")
    {
        static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2,
            mediaType = "application/vnd.docker.distribution.manifest.list.v2+json",
            manifests = new[] { new { platform = new { os = "linux", architecture }, digest = Digest(Encoding.UTF8.GetBytes(patch)) } }
        });
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Headers.Add("Docker-Content-Digest", Digest(validDigest ? bytes : []));
        return response;
    }
}

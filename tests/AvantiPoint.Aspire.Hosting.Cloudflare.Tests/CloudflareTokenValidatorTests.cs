using System.Net;
using AvantiPoint.Aspire.Hosting.Cloudflare.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests;

public class CloudflareTokenValidatorTests
{
    private const string Token = "fake-test-token";
    private const string Active = """{"success":true,"result":{"id":"test","status":"active"}}""";
    private const string Denied = """{"success":false,"errors":[{"code":1000,"message":"Rejected fake-test-token"}]}""";
    private const string AccountPath = "/client/v4/accounts/one/tokens/verify";
    private const string UserPath = "/client/v4/user/tokens/verify";

    [Fact]
    public async Task Active_account_token_is_verified_once_per_account_without_profile_access()
    {
        var handler = new VerificationHandler((HttpStatusCode.OK, Active), (HttpStatusCode.OK, Active));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };
        var validator = CreateValidator(http);
        var ct = TestContext.Current.CancellationToken;

        await validator.ValidateAsync(Token, "one", [CloudflareScopes.D1Edit], ct);
        await validator.ValidateAsync(Token, "one", [CloudflareScopes.WorkersR2StorageEdit], ct);
        await validator.ValidateAsync(Token, "two", [CloudflareScopes.D1Edit], ct);

        Assert.Equal([AccountPath, "/client/v4/accounts/two/tokens/verify"], handler.Paths);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task User_token_is_verified_after_account_authentication_rejection(HttpStatusCode status)
    {
        var handler = new VerificationHandler((status, Denied), (HttpStatusCode.OK, Active));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };

        await CreateValidator(http).ValidateAsync(Token, "one", [], TestContext.Current.CancellationToken);

        Assert.Equal([AccountPath, UserPath], handler.Paths);
    }

    [Fact]
    public async Task Legacy_verification_without_account_uses_user_endpoint()
    {
        var handler = new VerificationHandler((HttpStatusCode.OK, Active));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };

        await CreateValidator(http).ValidateAsync(Token, [], TestContext.Current.CancellationToken);

        Assert.Equal([UserPath], handler.Paths);
    }

    [Fact]
    public async Task Rejected_token_is_not_cached_or_echoed_in_the_exception()
    {
        var handler = new VerificationHandler((HttpStatusCode.Unauthorized, Denied), (HttpStatusCode.Unauthorized, Denied), (HttpStatusCode.OK, Active));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };
        var validator = CreateValidator(http);
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<CloudflareApiException>(() => validator.ValidateAsync(Token, "one", [], ct));
        Assert.DoesNotContain(Token, error.ToString());
        await validator.ValidateAsync(Token, "one", [], ct);
        Assert.Equal([AccountPath, UserPath, AccountPath], handler.Paths);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":{"status":"disabled"}}""")]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":null}""")]
    [InlineData(HttpStatusCode.TooManyRequests, Denied)]
    [InlineData(HttpStatusCode.InternalServerError, Active)]
    public async Task Inactive_or_failed_account_verification_stops_without_fallback(HttpStatusCode status, string body)
    {
        var handler = new VerificationHandler((status, body));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };

        await Assert.ThrowsAsync<CloudflareApiException>(() =>
            CreateValidator(http).ValidateAsync(Token, "one", [], TestContext.Current.CancellationToken));
        Assert.Equal([AccountPath], handler.Paths);
    }

    [Fact]
    public async Task Pages_accepts_a_regular_user_token_without_probing_project_access()
    {
        var handler = new VerificationHandler((HttpStatusCode.Unauthorized, Denied), (HttpStatusCode.OK, Active));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };
        await CreateValidator(http).ValidateAsync(Token, "one", [CloudflareScopes.PagesEdit], TestContext.Current.CancellationToken);
        Assert.Equal([AccountPath, UserPath], handler.Paths);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, Denied)]
    [InlineData(HttpStatusCode.Unauthorized, """{"success":false,"errors":[{"code":123}]}""")]
    public async Task Pages_probe_requires_matching_rejections_from_both_endpoints(HttpStatusCode accountStatus, string body)
    {
        var handler = new VerificationHandler((accountStatus, body), (HttpStatusCode.Unauthorized, Denied));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };
        await Assert.ThrowsAsync<CloudflareApiException>(() =>
            CreateValidator(http).ValidateAsync(Token, "one", [CloudflareScopes.PagesEdit], TestContext.Current.CancellationToken));
        Assert.Equal([AccountPath, UserPath], handler.Paths);
    }

    [Fact]
    public async Task Wrangler_OAuth_probe_requires_the_exact_Pages_account_and_cannot_authorize_other_services()
    {
        var rejected = (HttpStatusCode.Unauthorized, Denied);
        var handler = new VerificationHandler(rejected, rejected, (HttpStatusCode.OK, """{"success":true,"result":[]}"""),
            rejected, rejected, rejected, rejected, (HttpStatusCode.Forbidden, Denied));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };
        var validator = CreateValidator(http);
        var ct = TestContext.Current.CancellationToken;

        await validator.ValidateAsync(Token, "one", [CloudflareScopes.PagesEdit], ct);
        await Assert.ThrowsAsync<CloudflareApiException>(() =>
            validator.ValidateAsync(Token, "one", [CloudflareScopes.PagesEdit, CloudflareScopes.D1Edit], ct));
        await Assert.ThrowsAsync<CloudflareApiException>(() =>
            validator.ValidateAsync(Token, "two", [CloudflareScopes.PagesEdit], ct));

        Assert.Equal([AccountPath, UserPath, "/client/v4/accounts/one/pages/projects?per_page=1",
            AccountPath, UserPath, "/client/v4/accounts/two/tokens/verify", UserPath,
            "/client/v4/accounts/two/pages/projects?per_page=1"], handler.Paths);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, Denied)]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":null}""")]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":{}}""")]
    [InlineData(HttpStatusCode.OK, "malformed")]
    [InlineData(HttpStatusCode.Unauthorized, Denied)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"success":true,"result":[]}""")]
    public async Task Failed_Pages_probe_is_rejected_and_redacted(HttpStatusCode status, string body)
    {
        var rejected = (HttpStatusCode.Unauthorized, Denied);
        var handler = new VerificationHandler(rejected, rejected, (status, body));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };

        var error = await Assert.ThrowsAsync<CloudflareApiException>(() =>
            CreateValidator(http).ValidateAsync(Token, "one", [CloudflareScopes.PagesEdit], TestContext.Current.CancellationToken));
        Assert.DoesNotContain(Token, error.ToString());
        Assert.Equal([AccountPath, UserPath, "/client/v4/accounts/one/pages/projects?per_page=1"], handler.Paths);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":{"status":"expired"}}""")]
    [InlineData(HttpStatusCode.Forbidden, Denied)]
    [InlineData(HttpStatusCode.Unauthorized, """{"success":false,"errors":[{"code":123}]}""")]
    [InlineData(HttpStatusCode.TooManyRequests, Denied)]
    public async Task Pages_probe_never_overrides_inactive_or_unexpected_user_verification(HttpStatusCode status, string body)
    {
        var handler = new VerificationHandler((HttpStatusCode.Unauthorized, Denied), (status, body));
        using var http = new HttpClient(handler) { BaseAddress = CloudflareApiClient.BaseAddress };

        await Assert.ThrowsAsync<CloudflareApiException>(() =>
            CreateValidator(http).ValidateAsync(Token, "one", [CloudflareScopes.PagesEdit], TestContext.Current.CancellationToken));
        Assert.Equal([AccountPath, UserPath], handler.Paths);
    }

    private static CloudflareTokenValidator CreateValidator(HttpClient http)
        => new(new CloudflareApiClient(http, NullLogger<CloudflareApiClient>.Instance), NullLogger<CloudflareTokenValidator>.Instance);

    private sealed class VerificationHandler(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            var response = responses[Paths.Count];
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(response.Status) { Content = new StringContent(response.Body) });
        }
    }
}

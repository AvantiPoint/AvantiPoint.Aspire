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

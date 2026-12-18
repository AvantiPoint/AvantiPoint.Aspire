using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

public class DashboardTestDiagnosticsTests
{
    [Fact]
    public void Only_known_categories_and_validated_http_events_survive()
    {
        var failure = new DashboardCliFailure("aspire deploy", 1, "user@example.invalid",
            "HTTP 403 at /accounts/secret Authorization: Bearer secret",
            ["GET access 200", "GET workers 403\nsecret", "POST exports 403", "GET /accounts/secret 404"]);
        Assert.Equal("aspire deploy failed (exit 1). forbidden, GET access 200, POST exports 403", failure.Message);
        Assert.Equal("unclassified", DashboardTestDiagnostics.Describe("arbitrary", "secret", []));
    }

    [Fact]
    public async Task Cleanup_failures_are_independent_and_sanitized()
    {
        var failures = new List<string>();
        await DashboardTestDiagnostics.TryCleanupAsync(failures, "destroy", 1,
            _ => throw new DashboardCliFailure("aspire destroy", 2, "secret", "ownership marker secret", []));
        await DashboardTestDiagnostics.TryCleanupAsync(failures, "collector", 1,
            _ => throw new InvalidOperationException("secret"));
        var verified = false;
        await DashboardTestDiagnostics.TryCleanupAsync(failures, "inventory", 1, token =>
        {
            verified = !token.IsCancellationRequested;
            return Task.CompletedTask;
        });
        Assert.True(verified);
        Assert.Equal(["destroy (aspire destroy failed (exit 2). worker-ownership)", "collector (unclassified)"], failures);
    }
}

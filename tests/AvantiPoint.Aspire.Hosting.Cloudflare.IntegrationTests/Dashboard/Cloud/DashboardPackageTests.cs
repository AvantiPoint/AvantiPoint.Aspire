using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

public class DashboardPackageTests
{
    [Fact(Timeout = 1_200_000)]
    public async Task Standalone_apphost_loads_worker_assets_and_resource_service_from_the_built_package()
    {
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DashboardAppHost.PackageVariable)),
            "Set AVP_DASHBOARD_TEST_PACKAGE to the built Cloudflare hosting .nupkg to check standalone consumption.");
        using var app = new DashboardAppHost();
        await app.PrepareAsync(TestContext.Current.CancellationToken);
        await app.PublishOfflineAsync(TestContext.Current.CancellationToken);
    }
}

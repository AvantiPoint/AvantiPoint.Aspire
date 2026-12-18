using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Edge;

public class DashboardWorkerTests
{
    [Fact]
    public async Task Worker_enforces_Access_and_isolates_telemetry_and_privileged_configuration()
    {
        var directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../Dashboard/Edge"));
        var result = await CliRunner.RunAsync("node", ["--test", "worker.test.mjs", "../Cloud/observer.test.mjs"], directory,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.StandardOutput + result.StandardError);
    }
}

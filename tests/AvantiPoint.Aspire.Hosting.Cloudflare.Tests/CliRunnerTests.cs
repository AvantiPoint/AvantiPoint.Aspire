using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests;

public class CliRunnerTests
{
    [Theory]
    [InlineData("npm.cmd", false)]
    [InlineData("dotnet", false)]
    [InlineData("wrangler", true)]
    public void Child_processes_receive_only_their_own_credentials(string command, bool deploy)
    {
        var environment = new Dictionary<string, string?>
        {
            ["CLOUDFLARE_DASHBOARD_READ_TOKEN"] = "reader",
            ["cloudflare_dashboard_otlp_key"] = "ingest",
            ["CLOUDFLARE_DASHBOARD_FORWARD_AUTHORIZATION"] = "collector",
            ["CLOUDFLARE_DASHBOARD_COMMAND_TOKEN"] = "signing-key",
            ["Parameters__cloudflare-api-token"] = "parameter",
            ["CLOUDFLARE_API_TOKEN"] = "deployer",
            ["NUGET_PACKAGES"] = "packages"
        };
        CliRunner.FilterInheritedCredentials(environment, command);
        Assert.Equal(deploy, environment.ContainsKey("CLOUDFLARE_API_TOKEN"));
        Assert.Equal("packages", environment["NUGET_PACKAGES"]);
        Assert.All(environment.Values, value => Assert.True(value == "packages" || value == "deployer"));
    }

    [Fact]
    public async Task Cancellation_Does_Not_Leave_The_Command_Running()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(TimeSpan.FromSeconds(15));
            // The child would write another file after cancellation if only the wait were canceled.
            var windows = OperatingSystem.IsWindows();
            var script = windows ? "deploy.cmd" : "deploy.sh";
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, script),
                windows
                    ? "@echo off\r\necho ready > ready\r\nping -n 3 127.0.0.1 > nul\r\necho done > done\r\n"
                    : "touch ready\nsleep 2\ntouch done\n", ct);
            var run = CliRunner.RunAsync(windows ? script : "/bin/sh", windows ? [] : [script],
                dir.FullName, cancellationToken: stop.Token);
            while (!File.Exists(Path.Combine(dir.FullName, "ready")) && !run.IsCompleted)
                await Task.Delay(25, stop.Token);
            Assert.True(File.Exists(Path.Combine(dir.FullName, "ready")));
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            Assert.False(File.Exists(Path.Combine(dir.FullName, "done")));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}

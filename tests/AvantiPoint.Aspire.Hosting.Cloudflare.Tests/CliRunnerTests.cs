using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests;

public class CliRunnerTests
{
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

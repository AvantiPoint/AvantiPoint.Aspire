using System.Text.Json;
using Aspire.Hosting;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Telemetry;

public class WorkerSecretDeploymentTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Secret_file_is_private_and_ephemeral_even_when_Wrangler_fails(bool success)
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var context = new CloudflareDeployContext
        {
            ApiToken = "deployment-secret",
            AccountId = "account",
            Environment = builder.AddCloudflareEnvironment().Resource,
            Step = null!,
        };
        var ct = TestContext.Current.CancellationToken;
        var wrangler = Substitute.For<IWranglerCli>();
        string[]? args = null;
        string? content = null;
        UnixFileMode? mode = null;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            wrangler.RunAsync(Arg.Any<IReadOnlyList<string>>(), directory.FullName, context.ApiToken, context.AccountId,
                    Arg.Any<ILogger>(), ct)
                .Returns(call =>
                {
                    args = call.ArgAt<IReadOnlyList<string>>(0).ToArray();
                    using var file = File.Open(args[2], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(file);
                    content = reader.ReadToEnd();
                    if (!OperatingSystem.IsWindows())
                        mode = File.GetUnixFileMode(args[2]);
                    if (!success) throw new InvalidOperationException(content);
                    return Task.FromResult(new CliResult { ExitCode = 0, StandardOutput = "", StandardError = "" });
                });
            var exception = await Record.ExceptionAsync(() => WorkerSecretDeployment.DeployAsync(
                wrangler, context, directory.FullName, new Dictionary<string, string> { ["SECRET"] = "ingest-secret" }, ct));
            if (success)
                Assert.Null(exception);
            else
            {
                Assert.IsType<InvalidOperationException>(exception);
                Assert.DoesNotContain("ingest-secret", exception.ToString());
            }
            Assert.NotNull(args);
            Assert.Equal(["deploy", "--secrets-file"], args[..2]);
            Assert.DoesNotContain("ingest-secret", string.Join(" ", args));
            Assert.DoesNotContain(directory.FullName, args[2]);
            Assert.False(File.Exists(args[2]));
            Assert.Equal("ingest-secret", JsonSerializer.Deserialize<Dictionary<string, string>>(content!)!["SECRET"]);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            await wrangler.Received(1).RunAsync(Arg.Any<IReadOnlyList<string>>(), directory.FullName, context.ApiToken,
                context.AccountId, NullLogger.Instance, ct);
        }
        finally
        {
            directory.Delete();
        }
    }

    [Fact]
    public async Task Worker_secret_rotation_and_disable_do_not_delete_unmanaged_bindings()
    {
        var handler = new WorkerSecretHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.cloudflare.com/client/v4/") };
        var client = new DashboardApiClient(http, "deploy-token");
        var owner = new ContainerSecretOwnership("account", "api", "shop", "stage");
        var ct = TestContext.Current.CancellationToken;
        var active = await owner.PrepareAsync(client, ContainerTelemetry.CreateSecrets("account", "api", true, "old", true, "restart-key"), ct);
        string marker = Assert.Single(active.Keys, k => k.StartsWith("ASPIRE_CF_OWNER_", StringComparison.Ordinal));
        handler.Names = [..active.Keys, "UNRELATED"];

        var other = new ContainerSecretOwnership("account", "api", "shop", "prod");
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.PrepareAsync(client, active, ct));

        var rotated = await owner.PrepareAsync(client, ContainerTelemetry.CreateSecrets("account", "api", true, "new", false, null), ct);
        Assert.Equal("new", rotated[ContainerTelemetry.IngestionSecret]);
        Assert.Empty(handler.Deleted);
        await owner.CleanupAsync(client, ct);
        Assert.Equal([ContainerTelemetry.RestartSecret], handler.Deleted);
        handler.Names = [..rotated.Keys, "UNRELATED"];
        await owner.PrepareAsync(client, new Dictionary<string, string>(), ct);
        await owner.CleanupAsync(client, ct);
        Assert.Equal([ContainerTelemetry.RestartSecret, ContainerTelemetry.IngestionSecret, marker], handler.Deleted);
    }
}

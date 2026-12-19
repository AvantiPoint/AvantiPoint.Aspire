using System.Text.Json;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.Logging.Abstractions;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;

/// <summary>Deploys code and encrypted Worker secrets atomically, including on the first deployment.</summary>
internal static class WorkerSecretDeployment
{
    public static async Task DeployAsync(
        IWranglerCli wrangler, CloudflareDeployContext context, string workingDirectory,
        IReadOnlyDictionary<string, string> secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        cancellationToken.ThrowIfCancellationRequested();
        // Never write input to Wrangler's project, build context or a predictable path.
        // CreateNew prevents following an existing file. On Windows the temp path is per-user.
        var path = Path.Combine(Path.GetTempPath(), $"aspire-worker-{Guid.NewGuid():N}.json");
        var options = new FileStreamOptions
        {
            Access = FileAccess.Write,
            Mode = FileMode.CreateNew,
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        await using var input = new FileStream(path, options);
        await JsonSerializer.SerializeAsync(input, secrets, cancellationToken: cancellationToken).ConfigureAwait(false);
        await input.FlushAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Do not forward subprocess diagnostics. Wrangler can print user-supplied bindings
            // (including private values) when reporting configuration or upload errors.
            var result = await wrangler.RunAsync(["deploy", "--secrets-file", path],
                workingDirectory, context.ApiToken, context.AccountId, NullLogger.Instance, cancellationToken).ConfigureAwait(false);
            if (!result.Success)
                throw new InvalidOperationException();
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(
                "Cloudflare Worker deployment with secrets failed. Verify Workers Scripts Write, container registry access, and Wrangler support for deploy --secrets-file.");
        }
    }
}

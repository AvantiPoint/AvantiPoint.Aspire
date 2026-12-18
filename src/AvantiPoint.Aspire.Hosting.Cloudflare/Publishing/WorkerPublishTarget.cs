using System.Net;
using System.Net.Http.Headers;
using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;

/// <summary>
/// Publish target for hand-authored Cloudflare Workers. The Worker owns its wrangler config and source,
/// so publish is a no-op; deploy/destroy shell out to <c>wrangler</c> in the Worker directory.
/// </summary>
internal sealed class WorkerPublishTarget(ILogger<WorkerPublishTarget> logger, IWranglerCli wrangler) : ICloudflarePublishTarget
{
    public bool CanHandle(IResource resource) => resource is CloudflareWorkerResource;

    public Task GenerateArtifactsAsync(CloudflarePublishContext context, IResource resource, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public async Task DeployAsync(CloudflareDeployContext context, IResource resource, CancellationToken cancellationToken)
    {
        var worker = (CloudflareWorkerResource)resource;
        logger.LogInformation("Deploying Worker '{Worker}' to Cloudflare...", worker.Name);
        await wrangler.RunAsync(
            ["deploy"],
            workingDirectory: worker.WorkerDirectory,
            apiToken: context.ApiToken,
            accountId: context.AccountId,
            logger: logger,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Deployed Worker '{Worker}'.", worker.Name);
    }

    public async Task DestroyAsync(CloudflareDeployContext context, IResource resource, CancellationToken cancellationToken)
    {
        var worker = (CloudflareWorkerResource)resource;
        try
        {
            await wrangler.RunAsync(
                ["delete", "--force"],
                workingDirectory: worker.WorkerDirectory,
                apiToken: context.ApiToken,
                accountId: context.AccountId,
                logger: logger,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (context.Environment.DashboardOptions.Enabled)
        {
            // Wrangler also checks for legacy Workers Sites KV namespaces after deleting
            // a plain script. A token without KV access can therefore fail after success.
            // Never suppress a failed deletion unless the exact script is absent.
            cancellationToken.ThrowIfCancellationRequested();
            var config = WorkerScriptName.LoadConfiguration(worker.WorkerDirectory);
            if (config?["name"]?.GetValue<string>() is not { } name ||
                config.ContainsKey("site") || config.ContainsKey("pages_build_output_dir") ||
                config.ContainsKey("containers") || config.ContainsKey("dispatch_namespace") ||
                (config["account_id"] is { } account && account.ToString() != context.AccountId))
                throw;

            using var http = context.Services.GetRequiredService<IHttpClientFactory>().CreateClient("CloudflareDashboard");
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"accounts/{Uri.EscapeDataString(context.AccountId)}/workers/scripts/{name}/settings");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.ApiToken);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.NotFound)
                throw;
            logger.LogInformation("Verified removal of Worker '{Worker}' after Wrangler reported a cleanup error.", name);
        }
    }
}

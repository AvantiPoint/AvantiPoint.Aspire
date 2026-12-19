using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Deployment;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Exports;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Images;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;

internal static class DashboardPipeline
{
    private static HttpClient Http(PipelineStepContext step)
        => step.Services.GetRequiredService<IHttpClientFactory>().CreateClient("CloudflareDashboard");

    public static async Task<DashboardDeployment> PrepareAsync(CloudflareEnvironmentResource environment,
        PipelineStepContext step, string token, string account)
    {
        using var http = Http(step);
        return await DashboardPlanner.CreateAsync(environment, step, account, new DashboardApiClient(http, token)).ConfigureAwait(false);
    }

    public static async Task PublishAsync(CloudflareEnvironmentResource environment, PipelineStepContext step, DashboardDeployment plan)
    {
        var ct = step.CancellationToken;
        using var registry = step.Services.GetRequiredService<IHttpClientFactory>().CreateClient("DashboardRegistry");
        var image = await new DashboardImageResolver(registry).ResolveAsync(environment.DashboardOptions.Version, ct).ConfigureAwait(false);
        if (image.Warning is not null) step.Logger.LogWarning("{DashboardImageWarning}", image.Warning);
        step.Logger.LogInformation("Publishing Aspire Dashboard {Version} at digest {Digest}.", image.Version, image.Digest);
        var inventory = await DashboardInventoryBuilder.BuildAsync(plan.ApplicationName, plan.EnvironmentName, environment,
            step.Model, step.ExecutionContext, ct).ConfigureAwait(false);
        if (environment.SharedDashboard is not null) plan.SharedInventory = inventory;
        await DashboardArtifacts.WriteContainerAsync(plan.Directory, image.Reference, inventory, ct).ConfigureAwait(false);
        await DashboardArtifacts.WriteWorkersAsync(plan, environment.DashboardOptions, null, ct).ConfigureAwait(false);
    }

    public static async Task DeployAsync(CloudflareDeployContext context, DashboardDeployment plan)
    {
        var step = context.Step;
        var ct = step.CancellationToken;
        var options = context.Environment.DashboardOptions;
        if (context.Environment.SharedDashboard is { } shared)
            await DashboardArtifacts.ResolveSharedEndpointsAsync(plan, shared, step.ExecutionContext, ct).ConfigureAwait(false);
        var config = step.Services.GetRequiredService<IConfiguration>();
        var secrets = DashboardCredentials.Resolve(plan, options, config, context.ApiToken);
        var isCi = new[] { "CI", "GITHUB_ACTIONS", "TF_BUILD", "GITLAB_CI", "BUILDKITE", "JENKINS_URL" }
            .Any(key => config[key] is { Length: > 0 } value && value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase));
        using var http = Http(step);
        var api = new DashboardApiClient(http, context.ApiToken);
        var workers = new DashboardWorkerDeployer(api, step.Services.GetRequiredService<IWranglerCli>(), context, step.Logger);
        await workers.CheckOwnershipAsync(plan.WorkerName, ct).ConfigureAwait(false);
        await workers.CheckOwnershipAsync(plan.IngestionWorkerName, ct).ConfigureAwait(false);

        if (options.Domain is not null)
            await workers.CheckDomainAsync(plan.WorkerName, options.Domain, ct).ConfigureAwait(false);
        if (options.IngestionDomain is not null && plan.TelemetryEnabled)
            await workers.CheckDomainAsync(plan.IngestionWorkerName, options.IngestionDomain, ct).ConfigureAwait(false);

        // Never expose the Worker before the policy is effective. Leave the restrictive
        // application in place after interruptions. A retry reconciles the same names.
        var access = await new DashboardAccessProvisioner(api).EnsureAsync(plan.AccountId, plan.WorkerName,
            plan.BrowserEndpoint.Host, options.AccessMode, options.AllowedEmails?.Split(',',
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [],
            options.SessionDuration, isCi, ct).ConfigureAwait(false);
        // The policy is managed in Access. Keep its user identities out of published files and Wrangler logs.
        secrets["ACCESS_EMAILS"] = DashboardCredentials.AccessEmails(access, options.AccessMode);
        await DashboardArtifacts.WriteWorkersAsync(plan, options, access, ct).ConfigureAwait(false);
        await workers.DeployAsync(plan.WorkerName, plan.Directory, secrets, true, ct).ConfigureAwait(false);
        if (plan.TelemetryEnabled)
            await workers.DeployAsync(plan.IngestionWorkerName, plan.IngestionDirectory, new Dictionary<string, string>(), false, ct).ConfigureAwait(false);
        else
            await workers.DeleteAsync(plan.IngestionWorkerName, false, ct).ConfigureAwait(false);
    }

    public static async Task CompleteAsync(CloudflareDeployContext context, DashboardDeployment plan)
    {
        var step = context.Step;
        using var http = Http(step);
        var exports = new DashboardExports(new DashboardApiClient(http, context.ApiToken), http);
        if (plan.ExportWorkerTelemetry)
            await exports.EnsureAsync(plan, step.CancellationToken).ConfigureAwait(false);
        else if (plan.WorkerNames.Count > 0)
            await exports.DeleteAsync(plan, step.CancellationToken).ConfigureAwait(false);

        step.Summary.Add("Cloudflare Dashboard", plan.BrowserEndpoint.AbsoluteUri);
        step.Logger.LogInformation("Cloudflare Dashboard: {DashboardUrl}", plan.BrowserEndpoint);
        if (plan.TelemetryEnabled)
        {
            step.Summary.Add("Cloudflare OTLP", plan.IngestionEndpoint.AbsoluteUri);
            step.Logger.LogInformation("Cloudflare OTLP: {IngestionUrl}", plan.IngestionEndpoint);
        }
    }

    public static async Task DestroyAsync(CloudflareDeployContext context)
    {
        var step = context.Step;
        var ct = step.CancellationToken;
        using var http = Http(step);
        var api = new DashboardApiClient(http, context.ApiToken);
        var plan = await DashboardPlanner.CreateAsync(context.Environment, step, context.AccountId, api).ConfigureAwait(false);
        var workers = new DashboardWorkerDeployer(api, step.Services.GetRequiredService<IWranglerCli>(), context, step.Logger);
        await workers.CheckOwnershipAsync(plan.WorkerName, ct).ConfigureAwait(false);
        await workers.CheckOwnershipAsync(plan.IngestionWorkerName, ct).ConfigureAwait(false);
        if (plan.WorkerNames.Count > 0)
            await new DashboardExports(api, http).DeleteAsync(plan, ct).ConfigureAwait(false);
        await workers.DeleteAsync(plan.IngestionWorkerName, false, ct).ConfigureAwait(false);
        await workers.DeleteAsync(plan.WorkerName, true, ct).ConfigureAwait(false);
        // Last so a failed deletion can never leave a publicly exposed application.
        await new DashboardAccessProvisioner(api).DeleteAsync(plan.AccountId, plan.WorkerName, plan.BrowserEndpoint.Host, ct).ConfigureAwait(false);
    }
}

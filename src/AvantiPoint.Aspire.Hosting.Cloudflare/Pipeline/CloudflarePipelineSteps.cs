using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Pipeline;

/// <summary>
/// Builds the pipeline steps that hijack <c>aspire publish</c>/<c>aspire deploy</c> for a Cloudflare
/// environment. Exposed as a static factory (taking just the environment) so the step graph —
/// names, ordering and tags — is unit-testable without running the pipeline.
/// </summary>
internal static class CloudflarePipelineSteps
{
    public static string ValidateTokenStepName(CloudflareEnvironmentResource env) => $"cloudflare-validate-token-{env.Name}";
    public static string PublishStepName(CloudflareEnvironmentResource env) => $"cloudflare-publish-{env.Name}";
    public static string DeployStepName(CloudflareEnvironmentResource env) => $"cloudflare-deploy-{env.Name}";
    public static string DestroyDashboardStepName(CloudflareEnvironmentResource env) => $"cloudflare-destroy-dashboard-{env.Name}";
    public static string DestroyStepName(CloudflareEnvironmentResource env) => $"cloudflare-destroy-{env.Name}";

    /// <summary>Creates the validate/publish/deploy/destroy steps for the environment.</summary>
    public static IEnumerable<PipelineStep> CreateSteps(CloudflareEnvironmentResource env)
    {
        // Token validation runs first and gates every phase (publish, deploy, destroy).
        var validate = new PipelineStep
        {
            Name = ValidateTokenStepName(env),
            Description = $"Validate Cloudflare API token for '{env.Name}'",
            Action = ctx => ValidateTokenAsync(env, ctx),
        };
        validate.DependsOn(WellKnownPipelineSteps.ProcessParameters);
        validate.RequiredBy(WellKnownPipelineSteps.PublishPrereq);
        validate.RequiredBy(WellKnownPipelineSteps.DeployPrereq);
        validate.RequiredBy(WellKnownPipelineSteps.DestroyPrereq);
        yield return validate;

        var publish = new PipelineStep
        {
            Name = PublishStepName(env),
            Description = $"Generate Cloudflare artifacts for '{env.Name}'",
            Action = ctx => PublishAsync(env, ctx),
        };
        publish.DependsOn(WellKnownPipelineSteps.PublishPrereq);
        publish.RequiredBy(WellKnownPipelineSteps.Publish);
        yield return publish;

        var deploy = new PipelineStep
        {
            Name = DeployStepName(env),
            Description = $"Deploy '{env.Name}' resources to Cloudflare",
            Action = ctx => DeployAsync(env, ctx),
        };
        deploy.DependsOn(WellKnownPipelineSteps.DeployPrereq);
        deploy.DependsOn(WellKnownPipelineSteps.Publish);
        deploy.RequiredBy(WellKnownPipelineSteps.Deploy);
        yield return deploy;

        var destroy = new PipelineStep
        {
            Name = DestroyStepName(env),
            Description = $"Destroy '{env.Name}' resources on Cloudflare",
            Action = ctx => DestroyAsync(env, ctx),
        };
        destroy.DependsOn(WellKnownPipelineSteps.DestroyPrereq);
        destroy.RequiredBy(WellKnownPipelineSteps.Destroy);
        yield return destroy;

        // An explicit 'aspire do' target. Never make it a prerequisite of deploy or publish.
        if (env.DashboardOptions.Enabled)
        {
            var dashboard = new PipelineStep
            {
                Name = DestroyDashboardStepName(env),
                Description = $"Remove only the Cloudflare Dashboard for '{env.Name}'",
                Action = async ctx =>
                {
                    if (!ctx.ExecutionContext.IsPublishMode)
                        throw new InvalidOperationException("Dashboard cleanup is available only through the deployment pipeline.");
                    var (token, account) = await ResolveCredentialsAsync(env, ctx).ConfigureAwait(false);
                    await DashboardPipeline.DestroyAsync(new CloudflareDeployContext
                    {
                        Step = ctx, Environment = env, ApiToken = token, AccountId = account
                    }).ConfigureAwait(false);
                },
            };
            dashboard.DependsOn(ValidateTokenStepName(env));
            yield return dashboard;
        }
    }

    private static IEnumerable<(IResource Resource, ICloudflarePublishTarget Target)> ResourcesFor(
        CloudflareEnvironmentResource env,
        PipelineStepContext ctx)
    {
        var targets = ctx.Services.GetServices<ICloudflarePublishTarget>().ToList();
        foreach (var resource in ctx.Model.Resources.Where(r => BelongsTo(r, env)))
        {
            var target = targets.FirstOrDefault(t => t.CanHandle(resource));
            if (target is not null)
            {
                yield return (resource, target);
            }
        }
    }

    // A resource belongs to an environment if it is one of ours (ICloudflareResource, e.g. R2) or an
    // existing Aspire resource we attached to the environment via annotation (e.g. a JS app for Pages).
    private static bool BelongsTo(IResource resource, CloudflareEnvironmentResource env)
    {
        if (resource is ICloudflareResource cloudflareResource && ReferenceEquals(cloudflareResource.Environment, env))
        {
            return true;
        }

        return resource.Annotations.OfType<ICloudflareTargetAnnotation>().Any(a => ReferenceEquals(a.Environment, env));
    }

    private static async Task ValidateTokenAsync(CloudflareEnvironmentResource env, PipelineStepContext ctx)
    {
        var (token, account) = await ResolveCredentialsAsync(env, ctx).ConfigureAwait(false);
        if (ctx.ExecutionContext.IsPublishMode && env.DashboardOptions.Enabled)
        {
            var dashboard = env.DashboardOptions;
            env.RequireScopes(CloudflareScopes.WorkersScriptsEdit, CloudflareScopes.ContainersEdit,
                CloudflareScopes.AccessApplicationsEdit, CloudflareScopes.AccessOrganizationRead);
            if (dashboard.AccessMode == CloudflareDashboardAccessMode.DeployerOnly)
                env.RequireScopes(CloudflareScopes.UserDetailsRead);
            if (dashboard.Domain is not null || (dashboard.TelemetryEnabled && dashboard.IngestionDomain is not null))
                env.RequireScopes(CloudflareScopes.ZoneRead, CloudflareScopes.WorkersRoutesEdit);
            if (dashboard.ExportWorkerTelemetry && dashboard.TelemetryEnabled &&
                ctx.Model.Resources.Any(r => BelongsTo(r, env) &&
                    (r is CloudflareWorkerResource || r.Annotations.OfType<CloudflareContainerAnnotation>().Any())))
                env.RequireScopes(CloudflareScopes.WorkersObservabilityEdit);
        }
        var validator = ctx.Services.GetRequiredService<CloudflareTokenValidator>();
        await validator.ValidateAsync(token, account, env.RequiredScopes, ctx.CancellationToken).ConfigureAwait(false);
    }

    private static async Task PublishAsync(CloudflareEnvironmentResource env, PipelineStepContext ctx)
    {
        var publishContext = new CloudflarePublishContext { Step = ctx, Environment = env };
        if (env.SharedDashboard is not null && !env.DashboardOptions.Enabled)
            throw new InvalidOperationException("A shared Dashboard cannot be disabled on its hosting environment.");
        if (env.DashboardOptions.Enabled && ctx.ExecutionContext.IsPublishMode)
        {
            var (token, account) = await ResolveCredentialsAsync(env, ctx).ConfigureAwait(false);
            env.Dashboard = await DashboardPipeline.PrepareAsync(env, ctx, token, account).ConfigureAwait(false);
            if (env.SharedDashboard is { } shared)
                await shared.BindAsync(env.Dashboard, publishContext, token).ConfigureAwait(false);
        }
        foreach (var (resource, target) in ResourcesFor(env, ctx))
        {
            await target.GenerateArtifactsAsync(publishContext, resource, ctx.CancellationToken).ConfigureAwait(false);
        }
        if (env.Dashboard is { } plan)
            await DashboardPipeline.PublishAsync(env, ctx, plan).ConfigureAwait(false);
    }

    private static async Task DeployAsync(CloudflareEnvironmentResource env, PipelineStepContext ctx)
    {
        var (token, account) = await ResolveCredentialsAsync(env, ctx).ConfigureAwait(false);
        var deployContext = new CloudflareDeployContext { Step = ctx, Environment = env, ApiToken = token, AccountId = account };
        if (env.DashboardOptions.Enabled && ctx.ExecutionContext.IsPublishMode)
            await DashboardPipeline.DeployAsync(deployContext, env.Dashboard ?? throw new InvalidOperationException("Publish the Dashboard before deploying.")).ConfigureAwait(false);
        foreach (var (resource, target) in ResourcesFor(env, ctx))
        {
            await target.DeployAsync(deployContext, resource, ctx.CancellationToken).ConfigureAwait(false);
        }
        if (env.Dashboard is { } deployed)
            await DashboardPipeline.CompleteAsync(deployContext, deployed).ConfigureAwait(false);
    }

    private static async Task DestroyAsync(CloudflareEnvironmentResource env, PipelineStepContext ctx)
    {
        var (token, account) = await ResolveCredentialsAsync(env, ctx).ConfigureAwait(false);
        var deployContext = new CloudflareDeployContext { Step = ctx, Environment = env, ApiToken = token, AccountId = account };
        // A failed application deletion must not strand the diagnostic infrastructure.
        // Keep the Access application in place until its protected Worker is gone.
        List<Exception> failures = [];
        foreach (var (resource, target) in ResourcesFor(env, ctx))
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                await target.DestroyAsync(deployContext, resource, ctx.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failures.Add(error);
            }
        }
        if (env.DashboardOptions.Enabled && ctx.ExecutionContext.IsPublishMode)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                await DashboardPipeline.DestroyAsync(deployContext).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failures.Add(error);
            }
        }
        if (failures.Count != 0)
            throw new AggregateException("Cloudflare cleanup was incomplete. Retry destroy with the same application and environment.", failures);
    }

    private static async Task<(string Token, string AccountId)> ResolveCredentialsAsync(
        CloudflareEnvironmentResource env,
        PipelineStepContext ctx)
    {
        var token = await env.ApiToken.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false) ?? string.Empty;
        var account = await env.AccountId.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false) ?? string.Empty;
        return (token, account);
    }
}

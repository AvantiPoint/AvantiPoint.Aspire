using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Pipeline;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AvantiPoint.Aspire.Hosting.Cloudflare;

/// <summary>A reference to the single Dashboard deployed by a Cloudflare environment.</summary>
[AspireExport]
public sealed class SharedDashboardResource : Resource, IResourceWithParent<CloudflareEnvironmentResource>
{
    internal SharedDashboardResource(string name, CloudflareEnvironmentResource parent) : base(name) => Parent = parent;

    public CloudflareEnvironmentResource Parent { get; }
    internal ParameterResource Endpoint { get; private set; } = null!;
    internal ParameterResource Headers { get; private set; } = null!;
    internal ParameterResource Attributes { get; private set; } = null!;
    internal Dictionary<IResource, SharedDashboardMember> Members { get; } = new(ReferenceEqualityComparer.Instance);

    internal void ConfigureDeployment(IDistributedApplicationBuilder builder)
    {
        // Azure needs secure Bicep parameters while building the app model. Assign their
        // values only after parameter processing so no header is embedded in the template.
        ParameterResource Output(string suffix, bool secret = false) =>
            builder.AddParameter($"{Name}-otlp-{suffix}", () => string.Empty, secret: secret).AsOptional().Resource;
        Endpoint = Output("endpoint");
        Headers = Output("headers", secret: true);
        Attributes = Output("attributes");

        builder.Pipeline.AddPipelineConfiguration(context =>
        {
            if (Members.Count == 0) return Task.CompletedTask;
            var compute = context.GetSteps(WellKnownPipelineTags.DeployCompute).ToArray();
            // Publish supplies the receiver address to Azure. Only deployment of the
            // Dashboard image waits for Azure's assigned application hostnames.
            compute.DependsOn(CloudflarePipelineSteps.PublishStepName(Parent));
            context.Steps.Where(s => s.Name == CloudflarePipelineSteps.DeployStepName(Parent)).DependsOn(compute);
            return Task.CompletedTask;
        });
    }

    internal async Task BindAsync(DashboardDeployment plan, CloudflarePublishContext context, string token)
    {
        if (Members.Count == 0 || !plan.AutomaticTelemetry) return;
        var step = context.Step;
        var ct = step.CancellationToken;
        DashboardCredentials.Resolve(plan, Parent.DashboardOptions, step.Services.GetRequiredService<IConfiguration>(), token);
        await Endpoint.SetValueAsync(plan.IngestionEndpoint.AbsoluteUri, ct).ConfigureAwait(false);
        await Headers.SetValueAsync($"Authorization=Bearer%20{plan.TelemetryToken}", ct).ConfigureAwait(false);
        await Attributes.SetValueAsync($"service.namespace={Uri.EscapeDataString(plan.ApplicationName)}," +
            $"deployment.environment.name={Uri.EscapeDataString(plan.EnvironmentName)},cloud.provider=azure,cloud.platform=azure.container_apps", ct).ConfigureAwait(false);
    }
}

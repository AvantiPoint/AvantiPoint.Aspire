using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using AvantiPoint.Aspire.Hosting.Cloudflare.Api;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Deployment;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing.Generators;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;

/// <summary>
/// Publishes a .NET project as a Cloudflare Container. During publish it builds the app and generates
/// the Dockerfile, Worker (Durable Object) shim and <c>wrangler.jsonc</c>; during deploy it runs
/// <c>wrangler deploy</c>, which builds the image, pushes it to Cloudflare's registry and deploys the Worker.
/// </summary>
internal sealed class ContainerPublishTarget(ILogger<ContainerPublishTarget> logger, IWranglerCli wrangler) : ICloudflarePublishTarget
{
    public bool CanHandle(IResource resource) => resource.Annotations.OfType<CloudflareContainerAnnotation>().Any();

    internal static string GetProjectPath(IResource resource)
        => resource switch
        {
            DotnetProjectResource project => project.GetProjectMetadata().ProjectPath,
            ProjectResource project when project.TryGetLastAnnotation<IProjectMetadata>(out var metadata) => metadata.ProjectPath,
            _ => throw new InvalidOperationException($"Resource '{resource.Name}' has no .NET project metadata for publishing a container image."),
        };

    public async Task GenerateArtifactsAsync(CloudflarePublishContext context, IResource resource, CancellationToken cancellationToken)
    {
        var annotation = GetAnnotation(resource);
        var projectPath = GetProjectPath(resource);
        var projectDir = Path.GetDirectoryName(projectPath)!;
        var assemblyName = Path.GetFileNameWithoutExtension(projectPath);

        var workingDirectory = Path.Combine(projectDir, "obj", "cloudflare");
        var appDirectory = Path.Combine(workingDirectory, "app");
        annotation.WorkingDirectory = workingDirectory;

        if (Directory.Exists(appDirectory))
        {
            Directory.Delete(appDirectory, recursive: true);
        }

        Directory.CreateDirectory(workingDirectory);
        // Do not leave a stale generated Worker available after a failed regeneration.
        var workerPath = Path.Combine(workingDirectory, "worker.js");
        File.Delete(workerPath);

        // 1. Build the app into <workdir>/app (the Dockerfile copies this in).
        logger.LogInformation("Publishing project '{Project}' for the Cloudflare Container...", resource.Name);
        var publish = await CliRunner.RunAsync(
            "dotnet",
            ["publish", projectPath, "-c", "Release", "--nologo", "-o", appDirectory],
            logger: logger,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!publish.Success)
        {
            throw new InvalidOperationException($"dotnet publish failed for '{resource.Name}' (exit {publish.ExitCode}).\n{publish.StandardError}");
        }

        // 2. Collect binding names only. Cloudflare supplies the values at runtime.
        var executionContext = context.Services.GetRequiredService<DistributedApplicationExecutionContext>();
        var bindingNames = await ContainerEnvironment.CollectBindingNamesAsync(resource, executionContext, cancellationToken).ConfigureAwait(false);
        annotation.PublishedBindingNames = bindingNames.Names;
        annotation.UsesDashboardTelemetry = bindingNames.Telemetry is not null;
        annotation.AllowsDashboardRestart = bindingNames.RestartWorker is not null;
        logger.LogInformation("Declaring {Count} runtime binding(s) for container '{Worker}'.", bindingNames.Count, annotation.WorkerName);

        // 3. Generate the Dockerfile, Worker shim, package.json and wrangler.jsonc.
        await File.WriteAllTextAsync(Path.Combine(workingDirectory, "Dockerfile"),
            DockerfileGenerator.Generate(assemblyName, annotation.Port), cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(workerPath,
            WorkerShimGenerator.GenerateWorker(annotation.ClassName, annotation.BindingName, annotation.Port, annotation.SleepAfter, bindingNames), cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(workingDirectory, "package.json"),
            WorkerShimGenerator.GeneratePackageJson(annotation.WorkerName), cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(workingDirectory, "wrangler.jsonc"),
            WranglerContainerConfigGenerator.Generate(annotation), cancellationToken).ConfigureAwait(false);

        // 4. Install the Worker's dependencies (@cloudflare/containers) so wrangler can bundle it.
        var npm = await CliRunner.RunAsync("npm", ["install"], workingDirectory, logger: logger, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!npm.Success)
        {
            throw new InvalidOperationException($"npm install failed for '{resource.Name}' (exit {npm.ExitCode}).\n{npm.StandardError}");
        }
    }

    public async Task DeployAsync(CloudflareDeployContext context, IResource resource, CancellationToken cancellationToken)
    {
        var annotation = GetAnnotation(resource);
        var workingDirectory = annotation.WorkingDirectory
            ?? throw new InvalidOperationException($"Container artifacts for '{resource.Name}' were not generated. Run the publish step first.");

        logger.LogInformation("Deploying container Worker '{Worker}' to Cloudflare...", annotation.WorkerName);
        var dashboard = annotation.Environment.Dashboard;
        var secrets = ContainerTelemetry.CreateSecrets(context.AccountId, annotation.WorkerName,
            annotation.UsesDashboardTelemetry, dashboard?.TelemetryToken,
            annotation.AllowsDashboardRestart, dashboard?.CommandToken);
        using var http = context.Services.GetRequiredService<IHttpClientFactory>().CreateClient("CloudflareDashboard");
        var management = new DashboardApiClient(http, context.ApiToken);
        var ownership = GetOwnership(context, annotation);
        secrets = await ownership.PrepareAsync(management, secrets, cancellationToken).ConfigureAwait(false);
        if (secrets.Count != 0)
        {
            await WorkerSecretDeployment.DeployAsync(wrangler, context, workingDirectory, secrets, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await wrangler.RunAsync(
                ["deploy"],
                workingDirectory: workingDirectory,
                apiToken: context.ApiToken,
                accountId: context.AccountId,
                logger: logger,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await ownership.CleanupAsync(management, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Deployed container Worker '{Worker}'.", annotation.WorkerName);

        // Attach any custom domains (Workers custom domains; Cloudflare manages DNS + SSL).
        var customDomains = resource.Annotations.OfType<CustomDomainAnnotation>().ToList();
        if (customDomains.Count > 0)
        {
            var apiClient = context.Services.GetRequiredService<ICloudflareApiClient>();
            foreach (var domain in customDomains)
            {
                var zoneId = await domain.GetZoneIdAsync(cancellationToken).ConfigureAwait(false);
                var hostname = await domain.GetHostnameAsync(cancellationToken).ConfigureAwait(false);
                await apiClient.AttachWorkersCustomDomainAsync(
                    context.ApiToken, context.AccountId, zoneId, hostname, annotation.WorkerName,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task DestroyAsync(CloudflareDeployContext context, IResource resource, CancellationToken cancellationToken)
    {
        var annotation = GetAnnotation(resource);
        var options = annotation.Environment.DashboardOptions;
        // A standalone destroy does not run publish and therefore has no generated binding names.
        // Require the server-side marker whenever automatic enrollment may have occurred.
        if (annotation.UsesDashboardTelemetry || annotation.AllowsDashboardRestart ||
            (annotation.PublishedBindingNames is null && options.Enabled &&
                (options.AllowRestart || (options.TelemetryEnabled && options.AutomaticTelemetry))))
        {
            using var http = context.Services.GetRequiredService<IHttpClientFactory>().CreateClient("CloudflareDashboard");
            var management = new DashboardApiClient(http, context.ApiToken);
            var cleanup = new ApplicationContainerCleanup(management, wrangler, context);
            await cleanup.DeleteAsync(annotation, GetOwnership(context, annotation), cancellationToken).ConfigureAwait(false);
            return;
        }

        await wrangler.RunAsync(
            ["delete", "--name", annotation.WorkerName],
            workingDirectory: annotation.WorkingDirectory,
            apiToken: context.ApiToken,
            accountId: context.AccountId,
            logger: logger,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static ContainerSecretOwnership GetOwnership(CloudflareDeployContext context, CloudflareContainerAnnotation annotation)
    {
        var host = context.Services.GetRequiredService<IHostEnvironment>();
        var options = annotation.Environment.DashboardOptions;
        var dashboard = annotation.Environment.Dashboard;
        return new ContainerSecretOwnership(context.AccountId, annotation.WorkerName,
            dashboard?.ApplicationName ?? options.ApplicationName ?? context.Services.GetService<IConfiguration>()?["AppHost:DashboardApplicationName"] ?? host.ApplicationName,
            dashboard?.EnvironmentName ?? options.EnvironmentName ?? $"{annotation.Environment.Name}-{host.EnvironmentName}");
    }

    private static CloudflareContainerAnnotation GetAnnotation(IResource resource)
        => resource.Annotations.OfType<CloudflareContainerAnnotation>().Last();
}

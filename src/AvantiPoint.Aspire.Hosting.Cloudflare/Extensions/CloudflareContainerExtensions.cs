using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AvantiPoint.Aspire.Hosting.Cloudflare;

/// <summary>Extension methods for deploying a .NET project as a Cloudflare Container.</summary>
public static class CloudflareContainerExtensions
{
    /// <summary>
    /// Deploys a project added with <c>AddDotnetProject</c> as a Cloudflare Container, using the
    /// application's single Cloudflare environment. During <c>aspire run</c> the project runs locally as usual.
    /// </summary>
    [AspireExport("publishDotnetProjectAsCloudflareContainer", MethodName = "publishAsCloudflareContainer", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<DotnetProjectResource> PublishAsCloudflareContainer(
        this IResourceBuilder<DotnetProjectResource> project,
        Action<CloudflareContainerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        return ConfigureContainer(project, project.ApplicationBuilder.GetCloudflareEnvironment(), configure);
    }

    /// <summary>Deploys a project added with <c>AddDotnetProject</c> into a specific Cloudflare environment.</summary>
    [AspireExport("publishDotnetProjectAsCloudflareContainerInEnvironment", MethodName = "publishAsCloudflareContainerInEnvironment", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<DotnetProjectResource> PublishAsCloudflareContainer(
        this IResourceBuilder<DotnetProjectResource> project,
        IResourceBuilder<CloudflareEnvironmentResource> environment,
        Action<CloudflareContainerOptions>? configure = null)
        => ConfigureContainer(project, environment, configure);

    /// <summary>Deploys a project added with <c>AddProject</c> using the application's single Cloudflare environment.</summary>
    [AspireExport("publishAsCloudflareContainer", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<ProjectResource> PublishAsCloudflareContainer(
        this IResourceBuilder<ProjectResource> project,
        Action<CloudflareContainerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        return ConfigureContainer(project, project.ApplicationBuilder.GetCloudflareEnvironment(), configure);
    }

    /// <summary>
    /// Deploys this project as a Cloudflare Container into a specific environment. Use this overload when
    /// the application has more than one Cloudflare environment.
    /// </summary>
    [AspireExport("publishAsCloudflareContainerInEnvironment", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<ProjectResource> PublishAsCloudflareContainer(
        this IResourceBuilder<ProjectResource> project,
        IResourceBuilder<CloudflareEnvironmentResource> environment,
        Action<CloudflareContainerOptions>? configure = null)
        => ConfigureContainer(project, environment, configure);

    private static IResourceBuilder<T> ConfigureContainer<T>(
        IResourceBuilder<T> project,
        IResourceBuilder<CloudflareEnvironmentResource> environment,
        Action<CloudflareContainerOptions>? configure) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(environment);

        var builder = project.ApplicationBuilder;
        environment.Resource.RequireScopes(CloudflareScopes.WorkersScriptsEdit);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ICloudflarePublishTarget, ContainerPublishTarget>());

        var options = new CloudflareContainerOptions();
        configure?.Invoke(options);

        var workerName = options.WorkerName ?? CloudflareNaming.WorkerName(project.Resource.Name);
        var className = CloudflareNaming.ClassName(project.Resource.Name);

        project.Resource.Annotations.Add(new CloudflareContainerAnnotation(environment.Resource)
        {
            WorkerName = workerName,
            ClassName = className,
            BindingName = CloudflareNaming.BindingName(className),
            Port = options.Port,
            MaxInstances = options.MaxInstances,
            InstanceType = options.InstanceType,
            SleepAfter = options.SleepAfter,
            CompatibilityDate = options.CompatibilityDate,
        });

        return project;
    }
}

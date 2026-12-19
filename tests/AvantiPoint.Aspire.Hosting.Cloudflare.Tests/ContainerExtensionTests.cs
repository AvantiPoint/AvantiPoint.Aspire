using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using AvantiPoint.Aspire.Hosting.Cloudflare;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using NSubstitute;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests;

public class ContainerExtensionTests
{
    private static IResourceBuilder<ProjectResource> AddApi(IDistributedApplicationBuilder builder)
        => builder.AddResource(new ProjectResource("api"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DotnetProject_Preserves_Project_Metadata_And_Configures_Container(bool explicitEnvironment)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Orders.Api.csproj");
            File.WriteAllText(path, """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
            var cf = builder.AddCloudflareEnvironment();
            var api = builder.AddDotnetProject("api", explicitEnvironment ? directory.FullName : path);
            IResourceBuilder<DotnetProjectResource> published = explicitEnvironment
                ? api.PublishAsCloudflareContainer(cf, options => options.Port = 5050)
                : api.PublishAsCloudflareContainer(options => options.Port = 5050);

            Assert.Same(api, published);
            Assert.Equal(path, ContainerPublishTarget.GetProjectPath(published.Resource));
            var annotation = Assert.Single(published.Resource.Annotations.OfType<CloudflareContainerAnnotation>());
            Assert.Same(cf.Resource, annotation.Environment);
            Assert.Equal(5050, annotation.Port);
            Assert.Contains(CloudflareScopes.WorkersScriptsEdit, cf.Resource.RequiredScopes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProjectResource_Still_Uses_The_Project_Metadata_Path()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        builder.AddCloudflareEnvironment();
        var api = AddApi(builder).PublishAsCloudflareContainer();
        var metadata = Substitute.For<IProjectMetadata>();
        metadata.ProjectPath.Returns("Api.csproj");
        api.Resource.Annotations.Add(metadata);

        Assert.Equal("Api.csproj", ContainerPublishTarget.GetProjectPath(api.Resource));
    }

    [Fact]
    public void PublishAsCloudflareContainer_Adds_Container_Annotation()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var cf = builder.AddCloudflareEnvironment();

        var api = AddApi(builder).PublishAsCloudflareContainer(cf);

        var annotation = Assert.Single(api.Resource.Annotations.OfType<ICloudflareTargetAnnotation>());
        Assert.Same(cf.Resource, annotation.Environment);
    }

    [Fact]
    public void PublishAsCloudflareContainer_Defaults_Names()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var cf = builder.AddCloudflareEnvironment();

        var api = AddApi(builder).PublishAsCloudflareContainer(cf);

        var annotation = Assert.Single(api.Resource.Annotations.OfType<CloudflareContainerAnnotation>());
        Assert.Equal("api", annotation.WorkerName);
        Assert.Equal("ApiContainer", annotation.ClassName);
        Assert.Equal("API_CONTAINER", annotation.BindingName);
        Assert.Equal(8080, annotation.Port);
    }

    [Fact]
    public void PublishAsCloudflareContainer_Honors_Options()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var cf = builder.AddCloudflareEnvironment();

        var api = AddApi(builder).PublishAsCloudflareContainer(cf, o =>
        {
            o.WorkerName = "orders";
            o.Port = 5000;
            o.MaxInstances = 10;
            o.InstanceType = "standard";
        });

        var annotation = Assert.Single(api.Resource.Annotations.OfType<CloudflareContainerAnnotation>());
        Assert.Equal("orders", annotation.WorkerName);
        Assert.Equal(5000, annotation.Port);
        Assert.Equal(10, annotation.MaxInstances);
        Assert.Equal("standard", annotation.InstanceType);
    }

    [Fact]
    public void PublishAsCloudflareContainer_Requires_Workers_Scope_And_Registers_Target()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var cf = builder.AddCloudflareEnvironment();

        AddApi(builder).PublishAsCloudflareContainer(cf);

        Assert.Contains(CloudflareScopes.WorkersScriptsEdit, cf.Resource.RequiredScopes);
        Assert.Contains(builder.Services, d =>
            d.ServiceType == typeof(ICloudflarePublishTarget) &&
            d.ImplementationType == typeof(ContainerPublishTarget));
    }
}

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.R2.Tests;

public class R2ParameterTests
{
    [Fact]
    public void Native_worker_binding_does_not_require_S3_credentials_to_publish()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", "."]);
        var environment = builder.AddCloudflareEnvironment();
        environment.AddR2Bucket("uploads").RunAsEmulator();

        Assert.True(environment.Resource.ApiToken.Required);
        Assert.True(environment.Resource.AccountId.Required);
        foreach (var name in new[] { "r2-access-key-id", "r2-secret-access-key" })
        {
            var key = Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == name);
            Assert.True(key.Secret);
            Assert.False(key.Required);
        }
    }

    [Fact]
    public void Adding_bucket_respects_explicitly_required_S3_credentials()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", "."]);
        var key = builder.AddParameter("r2-access-key-id", secret: true);
        builder.AddCloudflareEnvironment().AddR2Bucket("uploads");

        Assert.True(key.Resource.Required);
        Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == key.Resource.Name);
    }
}

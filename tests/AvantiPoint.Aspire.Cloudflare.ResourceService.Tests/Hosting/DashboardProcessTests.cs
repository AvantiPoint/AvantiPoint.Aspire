using AvantiPoint.Aspire.Cloudflare.ResourceService.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests.Hosting;

public sealed class DashboardProcessTests
{
    [Fact]
    public void Companion_only_receives_private_dashboard_configuration()
    {
        var config = CreateConfiguration();
        config["Dashboard:TelemetryLimits:MaxTraceCount"] = "500";
        config["Dashboard:Frontend:MaxConsoleLogCount"] = "42";
        config["CF_DASHBOARD_READ_TOKEN"] = "private-read-token";
        config["CF_DASHBOARD_COMMAND_TOKEN"] = "private-command-token";
        config["Dashboard:Otlp:AuthMode"] = "Unsecured";
        config["Dashboard:Unsecured:AllowAnonymous"] = "true";

        var start = DashboardProcess.CreateStartInfo(config);
        Assert.False(start.UseShellExecute);
        Assert.Empty(start.Arguments);
        Assert.Equal("ApiKey", start.Environment["Dashboard__Otlp__AuthMode"]);
        Assert.Equal("ApiKey", start.Environment["Dashboard__ResourceServiceClient__AuthMode"]);
        Assert.Equal("http://127.0.0.1:18891", start.Environment["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"]);
        Assert.Equal("500", start.Environment["Dashboard__TelemetryLimits__MaxTraceCount"]);
        Assert.Equal("42", start.Environment["Dashboard__Frontend__MaxConsoleLogCount"]);
        Assert.DoesNotContain("private-read-token", start.Environment.Values);
        Assert.DoesNotContain("private-command-token", start.Environment.Values);
        Assert.DoesNotContain("Dashboard__Unsecured__AllowAnonymous", start.Environment.Keys);
        Assert.DoesNotContain("PATH", start.Environment.Keys);
    }

    [Theory]
    [InlineData("Dashboard:ResourceServiceClient:ApiKey", null)]
    [InlineData("Dashboard:Otlp:PrimaryApiKey", "short")]
    [InlineData("Dashboard:TelemetryLimits:MaxMetricsCount", "-1")]
    public void Invalid_configuration_fails_closed_without_printing_values(string name, string? value)
    {
        var config = CreateConfiguration();
        config[name] = value;
        var error = Assert.Throws<InvalidOperationException>(() => DashboardProcess.CreateStartInfo(config));
        if (value != null)
            Assert.DoesNotContain(value, error.Message);
    }

    private static IConfiguration CreateConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Dashboard:ResourceServiceClient:ApiKey"] = new string('r', 32),
            ["Dashboard:Otlp:PrimaryApiKey"] = new string('t', 32),
            ["CF_DASHBOARD_APPLICATION"] = "app"
        }).Build();
}

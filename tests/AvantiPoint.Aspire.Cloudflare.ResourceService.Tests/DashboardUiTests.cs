using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Hosting;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Xunit;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Tests;

public sealed class DashboardUiTests
{
    [Fact(Timeout = 240_000)]
    public async Task Console_follows_new_events_and_restart_reaches_only_the_signed_application_endpoint()
    {
        var executable = Environment.GetEnvironmentVariable("CLOUDFLARE_DASHBOARD_UI_EXECUTABLE");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(executable),
            "Set CLOUDFLARE_DASHBOARD_UI_EXECUTABLE to the official Aspire 17 SDK Dashboard executable.");
        Assert.True(File.Exists(executable));
        var ct = TestContext.Current.CancellationToken;
        var handler = new DashboardUiHandler();
        using var provider = new HttpClient(handler);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var config = builder.Configuration;
        config["CF_DASHBOARD_ACCOUNT_ID"] = DashboardUiHandler.Account;
        config["CF_DASHBOARD_APPLICATION"] = "store";
        config["CF_DASHBOARD_ENVIRONMENT"] = "probe";
        config["CF_DASHBOARD_READ_TOKEN"] = handler.ReadKey;
        config["CF_DASHBOARD_COMMAND_TOKEN"] = handler.CommandKey;
        config["CF_DASHBOARD_ALLOW_RESTART"] = "true";
        config["CF_DASHBOARD_POLL_SECONDS"] = "5";
        config["Dashboard:ResourceServiceClient:ApiKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        config["Dashboard:Otlp:PrimaryApiKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var inventory = new DashboardInventory("store", "probe", [
            new DashboardResource { Name = "azure", Type = "AzureContainerAppEnvironment" },
            new DashboardResource
            {
                Name = "orders", Type = "AzureContainerApp", Parent = "azure",
                Endpoints = new() { ["https"] = "https://orders.sample.eastus2.azurecontainerapps.io" },
                Properties = new() { ["health.path"] = "/health" }
            },
            new DashboardResource
            {
                Name = "api", Type = "Container", CloudflareId = "store-api",
                Properties = new() { ["containerApplication"] = "store-api-container", ["allowsRestart"] = "true" }
            }
        ]);
        builder.Services.AddSingleton<IResourceSource>(new CloudflareResourceSource(
            provider, new LiveSettings(config, inventory), TimeProvider.System));
        await using var app = Program.CreateApp(builder, port: 0);
        await app.StartAsync(ct);

        var start = DashboardProcess.CreateStartInfo(config);
        start.FileName = executable;
        start.WorkingDirectory = Path.GetDirectoryName(executable)!;
        start.Environment.Remove("DOTNET_RUNNING_IN_CONTAINER");
        start.Environment["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"] = app.Urls.Single();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://{listener.LocalEndpoint}";
        start.Environment["ASPNETCORE_URLS"] = origin;
        start.Environment["ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL"] = "http://127.0.0.1:0";
        listener.Stop();
        var scratch = Directory.CreateTempSubdirectory("avp-ui-");
        if (OperatingSystem.IsWindows())
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["TMP"] = scratch.FullName;
        start.Environment["TEMP"] = scratch.FullName;
        start.Environment["TMPDIR"] = scratch.FullName;
        using var dashboard = new Process { StartInfo = start };
        var started = false;
        try
        {
            started = dashboard.Start();
            Assert.True(started);
            var ready = false;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            for (var i = 0; i < 120; i++)
            {
                Assert.False(dashboard.HasExited, "The Dashboard process exited before becoming ready.");
                try
                {
                    using var health = await http.GetAsync(origin + "/health", ct);
                    if (health.IsSuccessStatusCode)
                    {
                        ready = true;
                        break;
                    }
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException) { }
                await Task.Delay(500, ct);
            }

            Assert.True(ready, "The Dashboard did not become ready.");
            var browserPath = Environment.GetEnvironmentVariable("CLOUDFLARE_DASHBOARD_BROWSER");
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new()
            {
                Channel = browserPath is null ? OperatingSystem.IsWindows() ? "msedge" : "chrome" : null,
                ExecutablePath = browserPath
            });
            var page = await browser.NewPageAsync(new() { Locale = "en-US" });
            await page.GotoAsync(origin + "/resources");
            await page.Locator(".resource-row-link[aria-label='api']").WaitForAsync();
            await page.Locator(".resource-row-link[aria-label='orders']").ClickAsync();
            await page.GetByText("HTTP 200", new() { Exact = true }).First.WaitForAsync();
            await page.Locator("[aria-label='Parent: azure']").First.WaitForAsync();
            Assert.Equal(0, await page.Locator("[aria-label='Restart orders']").CountAsync());
            await page.GotoAsync(origin + "/consolelogs/resource/api");
            await page.GetByText("[redacted]").First.WaitForAsync();
            await page.GetByText("catalog-console-2").First.WaitForAsync();
            var text = await page.Locator("body").InnerTextAsync();
            Assert.False(text.Contains(handler.ReadKey, StringComparison.Ordinal));
            Assert.False(text.Contains(handler.CommandKey, StringComparison.Ordinal));
            await page.Locator(".resource-row-link[aria-label='api']").HoverAsync();
            await page.Locator("[aria-label='Restart api']").First.ClickAsync();
            await page.GetByText("Restart api in probe?").WaitForAsync();
            Assert.Equal(0, handler.RestartCount);
            await page.GetByRole(AriaRole.Button, new()
            {
                NameRegex = new System.Text.RegularExpressions.Regex("^(Yes|Ok|OK|Confirm|Restart)$")
            }).First.ClickAsync();
            await handler.Restarted.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            Assert.Equal(1, handler.RestartCount);
        }
        finally
        {
            if (started && !dashboard.HasExited)
            {
                dashboard.Kill(entireProcessTree: true);
                await dashboard.WaitForExitAsync(CancellationToken.None);
            }
            await app.StopAsync(CancellationToken.None);
            scratch.Delete(recursive: true);
        }
    }
}

using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Images;
using Microsoft.Playwright;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard;

public sealed class DashboardContainerTests
{
    [Theory(Timeout = 600_000)]
    [InlineData(null)]
    [InlineData("13.6.0")]
    public async Task Official_dashboard_connects_to_the_private_service_and_authenticates_otlp_after_restart(string? version)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CLOUDFLARE_DASHBOARD_DOCKER_TEST") == "1",
            "Set CLOUDFLARE_DASHBOARD_DOCKER_TEST=1 to build the official Dashboard image with Linux Docker.");

        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var image = await new DashboardImageResolver(http).ResolveAsync(version, ct);
        var resourcesPath = version == "13.6.0" ? "" : "resources";
        var directory = Directory.CreateTempSubdirectory("aspire-dashboard-");
        var name = $"avp-dashboard-{Guid.NewGuid():N}";
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        const string variable = "DASHBOARD__OTLP__PRIMARYAPIKEY";
        var created = false;
        var built = false;
        try
        {
            var inventory = new DashboardInventory("playground", "staging", [
                new DashboardResource { Name = "uploads", Type = "R2" },
                new DashboardResource { Name = "api", Type = "Container", References = ["uploads"] }
            ]);
            await DashboardArtifacts.WriteContainerAsync(directory.FullName, image.Reference, inventory, ct);
            await DockerAsync(["build", "--tag", name, "."], ct);
            built = true;
            await DockerAsync(["create", "--name", name, "--publish", "127.0.0.1::18888",
                "--publish", "127.0.0.1::18890", "--env", variable, "--env", "CF_DASHBOARD_APPLICATION=playground",
                "--env", "CF_DASHBOARD_ENVIRONMENT=staging", name], ct);
            created = true;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                await DockerAsync([attempt == 0 ? "start" : "restart", name], ct);
                var frontend = await GetEndpointAsync(18888);
                var otlp = await GetEndpointAsync(18890);
                await WaitUntilAsync(async () =>
                {
                    try
                    {
                        using var health = await http.GetAsync(new Uri(frontend, "health"), ct);
                        return health.IsSuccessStatusCode;
                    }
                    catch (HttpRequestException) { return false; }
                }, "Dashboard did not become ready.");

                using var page = await http.GetAsync(new Uri(frontend, resourcesPath), ct);
                page.EnsureSuccessStatusCode();

                var sample = new DashboardOtlpSample("api");
                foreach (var (signal, payload) in sample.Signals())
                {
                    var uri = new Uri(otlp, $"v1/{signal}");
                    using var unauthorized = JsonContent(payload);
                    using var rejected = await http.PostAsync(uri, unauthorized, ct);
                    Assert.True(rejected.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
                    using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent(payload) };
                    request.Headers.Add("x-otlp-api-key", key);
                    using var accepted = await http.SendAsync(request, ct);
                    accepted.EnsureSuccessStatusCode();
                }

                await VerifyResourceSubscriptionAsync(frontend, sample);
            }
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try
            {
                if (created)
                    await DockerAsync(["rm", "-f", name], timeout.Token);
            }
            finally
            {
                try
                {
                    if (built)
                        await DockerAsync(["image", "rm", name], timeout.Token);
                }
                finally
                {
                    directory.Delete(recursive: true);
                }
            }
        }

        async Task<string> DockerAsync(string[] args, CancellationToken token)
        {
            // Pass the per-test key through the process environment, never through command-line arguments.
            var result = await CliRunner.RunAsync("docker", args, directory.FullName,
                new Dictionary<string, string?> { [variable] = key }, cancellationToken: token);
            Assert.True(result.Success, result.StandardError.Replace(key, "[redacted]", StringComparison.Ordinal));
            return result.StandardOutput;
        }

        async Task<Uri> GetEndpointAsync(int port) =>
            new($"http://{(await DockerAsync(["port", name, $"{port}/tcp"], ct)).Trim()}/");

        static ByteArrayContent JsonContent(byte[] payload) =>
            new(payload) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };

        async Task VerifyResourceSubscriptionAsync(Uri frontend, DashboardOtlpSample sample)
        {
            // The Dashboard subscribes from an interactive Blazor circuit. Verifying the rendered
            // resources also catches protocol conversion failures after a successful gRPC response.
            var executable = Environment.GetEnvironmentVariable("CLOUDFLARE_DASHBOARD_BROWSER");
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new()
            {
                Channel = executable is null ? OperatingSystem.IsWindows() ? "msedge" : "chrome" : null,
                ExecutablePath = executable
            });
            var page = await browser.NewPageAsync(new() { Locale = "en-US", ViewportSize = new() { Width = 1440, Height = 960 } });
            var connected = false;
            page.WebSocket += (_, socket) => connected |= new Uri(socket.Url).AbsolutePath == "/_blazor";
            // The initial 13.6 route can be selected before resource discovery completes.
            // Exercise a new Blazor circuit as well as the initial connection. Require
            // the actual resources to be visible together, including after a VM restart.
            var observed = false;
            for (var navigation = 0; navigation < 2; navigation++)
            {
                connected = false;
                await page.GotoAsync(new Uri(frontend, resourcesPath).AbsoluteUri);
                try
                {
                    foreach (var resourceName in new[] { "uploads", "api" })
                        await page.GetByText(resourceName, new() { Exact = true }).Filter(new() { Visible = true })
                            .First.WaitForAsync(new() { Timeout = 45000 });
                    observed = true;
                }
                catch (TimeoutException)
                {
                    if (navigation == 0) continue;
                    var body = (await page.Locator("body").InnerTextAsync()).Replace(key, "[redacted]", StringComparison.Ordinal);
                    var sent = (await DockerAsync(["logs", name], ct)).Contains("WatchResources sent 2 resources", StringComparison.Ordinal);
                    Assert.Fail($"Missing rendered inventory. Blazor connected={connected}, gRPC snapshot sent={sent}. Page: {body[..Math.Min(700, body.Length)]}");
                }
                Assert.True(connected, "The Dashboard did not open a Blazor WebSocket.");
            }
            Assert.True(observed);
            await page.GotoAsync(new Uri(frontend, "structuredlogs/resource/api").AbsoluteUri);
            await page.GetByText(DashboardOtlpSample.Message).First.WaitForAsync();

            // Follow the exact span from the structured log. Fresh IDs prevent a stale
            // log from satisfying this check when the container restarts.
            var trace = page.Locator($"a[href*='{sample.TraceId}'][href*='{sample.SpanId}']").First;
            var displayedId = (await trace.InnerTextAsync()).Trim();
            Assert.NotEmpty(displayedId);
            await trace.ClickAsync();
            await page.Locator(".span-name-container").GetByText(DashboardOtlpSample.SpanName).First.WaitForAsync();

            await page.GotoAsync(new Uri(frontend, "traces/resource/api").AbsoluteUri);
            await page.Locator(".trace-name-container").Filter(new() { HasText = DashboardOtlpSample.SpanName })
                .GetByText(displayedId, new() { Exact = true }).First.WaitForAsync();

            // A listed instrument alone doesn't prove the Dashboard stored its data.
            var metricPath = $"metrics/resource/api?meter={DashboardOtlpSample.Meter}&instrument={DashboardOtlpSample.Instrument}";
            await page.GotoAsync(new Uri(frontend, metricPath).AbsoluteUri);
            var chart = page.Locator(".metrics-chart");
            await chart.GetByText(DashboardOtlpSample.Instrument, new() { Exact = true }).First.WaitForAsync();

            // The Dashboard loads metric tabs lazily. Select the table after the
            // instrument has mounted, then require a value from the rendered rows.
            try
            {
                await chart.Locator("#tab-Table").ClickAsync();
                var table = chart.Locator("#metric-table-container");
                await table.WaitForAsync();
                await table.GetByText("42.375", new() { Exact = true }).First.WaitForAsync();
            }
            catch (TimeoutException ex)
            {
                var body = (await chart.InnerTextAsync()).Replace(key, "[redacted]", StringComparison.Ordinal);
                Assert.Fail($"Metric table timeout. {ex.Message} Chart: {body[..Math.Min(500, body.Length)]}");
            }

            var logs = await DockerAsync(["logs", name], ct);
            Assert.False(logs.Contains(key, StringComparison.Ordinal), "The Dashboard leaked a test credential.");
            Assert.Contains("WatchResources sent 2 resources", logs, StringComparison.Ordinal);
        }

        async Task WaitUntilAsync(Func<Task<bool>> ready, string failure)
        {
            for (var i = 0; i < 60; i++)
            {
                if (await ready())
                    return;
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            Assert.Fail(failure);
        }
    }
}

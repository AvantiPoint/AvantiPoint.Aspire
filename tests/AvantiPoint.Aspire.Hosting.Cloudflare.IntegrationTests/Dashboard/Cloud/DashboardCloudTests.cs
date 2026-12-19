using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

public class DashboardCloudTests
{
    [Fact(Timeout = 3_600_000)]
    public async Task Isolated_deploy_redeploy_upgrade_and_destroy()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("AVP_DASHBOARD_LIVE") == "isolated",
            "Requires explicit opt-in to a Cloudflare Dashboard deployment test.");
        var account = Required("DASHBOARD_TEST_ACCOUNT_ID");
        var token = Required("DASHBOARD_TEST_DEPLOY_TOKEN");
        var read = Required("DASHBOARD_TEST_READ_TOKEN");
        var email = Required("DASHBOARD_TEST_EMAIL");
        var inspectWithdrawal = Environment.GetEnvironmentVariable("AVP_DASHBOARD_INSPECT_WITHDRAWAL") == "true";
        var inspect = Environment.GetEnvironmentVariable("AVP_DASHBOARD_INSPECT") == "true";
        if (!Regex.IsMatch(account, "^[a-f0-9]{32}$") || token == read || email.Contains(','))
            throw new InvalidOperationException("Use a test account, separate scoped runtime and deployment credentials, and one test identity.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(46));
        var ct = deadline.Token;
        using var app = new DashboardAppHost();
        await app.PrepareAsync(ct);
        var owner = "aspire-" + Hash($"{account}\n{app.Name}\nisolated");
        var ingest = owner + "-otlp";
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var command = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var variables = new Dictionary<string, string>
        {
            ["AVP_FIXTURE_NAME"] = app.Name, ["AVP_FIXTURE_EMAIL"] = email,
            ["CLOUDFLARE_ACCOUNT_ID"] = account, ["CLOUDFLARE_API_TOKEN"] = token,
            ["CLOUDFLARE_DASHBOARD_READ_TOKEN"] = read, ["CLOUDFLARE_DASHBOARD_OTLP_KEY"] = key
        };

        using var control = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"https://api.cloudflare.com/client/v4/accounts/{account}/")
        };
        var api = new DashboardApiClient(control, token);
        var runtime = new DashboardApiClient(control, read);
        var subdomain = (await api.SendAsync(HttpMethod.Get, "workers/subdomain", null, ct)).GetProperty("subdomain").GetString();
        if (subdomain is null || !Regex.IsMatch(subdomain, "^[a-z0-9-]+$"))
            throw new InvalidOperationException("The integration account must have a workers.dev subdomain.");
        var traffic = new DashboardTraffic(app, subdomain);
        variables["AVP_FIXTURE_FORWARD_WORKER"] = traffic.Sink;
        variables["CLOUDFLARE_DASHBOARD_FORWARD_AUTHORIZATION"] = traffic.Authorization;
        variables["CLOUDFLARE_DASHBOARD_COMMAND_TOKEN"] = command;
        var browser = $"{owner}.{subdomain}.workers.dev";
        var ingestion = $"https://{ingest}.{subdomain}.workers.dev";
        var probe = $"https://{app.Name}.{subdomain}.workers.dev";
        var destinations = "avp-" + Hash($"{account}/{owner}") + "-";

        // Reject any collision *before* entering the cleanup scope. Never destroy an existing deployment.
        // Login providers are shared across the account and survive application cleanup.
        // Require an existing Cloudflare provider before creating even the test collector.
        var providers = await FindOwnedAsync("access/identity_providers?per_page=20", 20,
            item => item.TryGetProperty("type", out var type) && type.GetString() == "cloudflare", ct);
        if (providers.Count == 0)
            throw new InvalidOperationException("Configure the Cloudflare login provider in the integration account before testing.");
        await VerifyStateAsync(false, ct);
        await app.VerifyRegistryEmptyAsync(owner, account, token, ct);
        await app.VerifyRegistryEmptyAsync(traffic.Container, account, token, ct);
        Console.WriteLine($"Isolated Dashboard deployment {owner}, application {app.Name}.");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
        var attemptedDeployment = false;
        var completed = false;
        try
        {
            await traffic.ProvisionAsync(account, token, ct);
            DashboardDeploymentSnapshot? previous = null;
            string? previousVersion = null;
            var attempt = 0;
            foreach (var version in new[] { "17.0.0", "17.0.0", "17.0.1" })
            {
                Console.WriteLine($"Deployment attempt {++attempt} of 3, Dashboard {version}.");
                // Reuse the same app and identity. Only the test allowlist changes on upgrade.
                // No invitation or email is sent to the non-routable placeholder.
                var withdrawn = inspectWithdrawal && attempt == 3;
                var allowed = withdrawn ? $"{app.Name}@example.invalid" : email;
                variables["AVP_FIXTURE_EMAIL"] = allowed;
                variables["AVP_FIXTURE_VERSION"] = version;
                attemptedDeployment = true;
                var output = await app.AspireAsync("deploy", variables, ct);
                if (new[] { token, read, key, command, traffic.Authorization }.Any(value => output.Contains(value, StringComparison.Ordinal)))
                    throw new InvalidOperationException("Deployment diagnostics exposed a test credential.");
                if (!output.Contains($"https://{browser}", StringComparison.Ordinal) || !output.Contains(ingestion, StringComparison.Ordinal))
                    throw new InvalidOperationException("The Aspire deployment did not return the isolated Dashboard and OTLP URLs.");
                await app.VerifyArtifactsAsync(owner, version, [token, read, key, command, traffic.Authorization, email], ct);
                var deployed = await VerifyStateAsync(true, ct)
                    ?? throw new InvalidOperationException("Cloudflare did not report the deployed Dashboard.");
                if (previous is not null)
                    deployed.VerifyContinuity(previous, upgrade: version != previousVersion);
                if (inspectWithdrawal)
                {
                    var policies = await api.SendAsync(HttpMethod.Get,
                        $"access/apps/{Uri.EscapeDataString(deployed.AccessId)}/policies?per_page=20", null, ct);
                    DashboardDeploymentSnapshot.VerifyAudience(policies, allowed);
                }
                previous = deployed;
                previousVersion = version;
                // A deployment token's visibility does not prove the companion's
                // separate read credential can discover the application.
                await DashboardProbes.EventuallyAsync(async () =>
                {
                    var deployments = await runtime.SendAsync(HttpMethod.Get, $"workers/scripts/{app.Name}/deployments", null, ct);
                    var applications = await runtime.SendAsync(HttpMethod.Get,
                        $"containers/applications?name={traffic.Container}", null, ct);
                    return deployments.GetProperty("deployments").GetArrayLength() != 0 &&
                        applications.EnumerateArray().Any(a => a.GetProperty("name").GetString() == traffic.Container);
                }, "The runtime token could not discover the probe Worker and container.", ct);
                await DashboardProbes.VerifyAsync(http, browser, ingestion, probe, app.Name + "-synthetic", key, ct);
                Console.WriteLine("Verified Access challenge, WebSocket protection and authenticated direct OTLP.");
                await ReportDeliveryAsync(ct);
                await traffic.VerifyAsync(http, account, command, ReportDeliveryAsync, ct);
                Console.WriteLine($"Verified {version} deployment, access enforcement and authenticated OTLP ingestion.");
                if (inspectWithdrawal ? attempt >= 2 : inspect && attempt == 3)
                {
                    // Keep fresh, uniquely identifiable traffic flowing for an interactive
                    // Cloudflare sign-in. Never print or automate use of an Access cookie.
                    var startup = await traffic.RequestAsync(http, ct);
                    var url = $"https://{browser}/resources";
                    var minutes = inspectWithdrawal ? 6 : 15;
                    var notice = withdrawn ? "dashboard-withdrawal-url" : "dashboard-inspection-url";
                    var expectation = withdrawn ? "verify denial after reauthentication" : "verify access";
                    Console.WriteLine($"Open {url} with the test account to {expectation}. Inspection ends in {minutes} minutes.");
                    if (Environment.GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } temp)
                        await File.WriteAllTextAsync(Path.Combine(temp, notice), url, ct);
                    for (var sample = 0; sample < minutes * 2; sample++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        var current = await traffic.RequestAsync(http, ct);
                        if (current != startup)
                        {
                            // A platform eviction can also change the process. Correlate this
                            // observation with the command result and the API's structured log.
                            Console.WriteLine($"Inspection sample {sample + 1} at {DateTimeOffset.UtcNow:O} observed a new API startup ID.");
                            startup = current;
                        }
                        using var response = await http.GetAsync(probe, ct);
                        response.EnsureSuccessStatusCode();
                    }
                }
            }
            completed = true;
        }
        finally
        {
            var failures = new List<string>();
            if (attemptedDeployment)
                await DashboardTestDiagnostics.TryCleanupAsync(failures, "destroy", 6, token => app.AspireAsync("destroy", variables, token));
            await DashboardTestDiagnostics.TryCleanupAsync(failures, "collector", 1, token => traffic.RemoveAsync(api, token));
            await DashboardTestDiagnostics.TryCleanupAsync(failures, "inventory", 1, token => VerifyStateAsync(false, token));
            await DashboardTestDiagnostics.TryCleanupAsync(failures, "Dashboard images", 1, cancel => app.VerifyRegistryEmptyAsync(owner, account, token, cancel));
            await DashboardTestDiagnostics.TryCleanupAsync(failures, "API images", 1, cancel => app.VerifyRegistryEmptyAsync(traffic.Container, account, token, cancel));
            if (failures.Count == 0)
                Console.WriteLine($"Verified removal of {owner}, its ingestion Worker, Container, Access application, OTLP destinations and {app.Name}.");
            else
            {
                var summary = "Cleanup failures: " + string.Join("; ", failures);
                // Preserve the primary exception and its original stack if deployment failed.
                if (completed) throw new InvalidOperationException(summary);
                Console.WriteLine(summary);
            }
        }

        async Task ReportDeliveryAsync(CancellationToken cancellation)
        {
            var exports = await FindOwnedAsync("workers/observability/destinations?perPage=50&orderBy=created&order=asc", 50,
                item => item.GetProperty("name").GetString()?.StartsWith(destinations, StringComparison.Ordinal) == true, cancellation);
            foreach (var signal in new[] { "logs", "traces" })
            {
                var target = exports.Single(item => item.GetProperty("name").GetString() == destinations + signal);
                var scripts = target.GetProperty("scripts");
                var attached = scripts.EnumerateArray().Any(s => s.GetString() == app.Name);
                var slugMatchesName = target.GetProperty("name").GetString() == target.GetProperty("slug").GetString();
                var config = target.GetProperty("configuration");
                config.TryGetProperty("jobStatus", out var status);
                string Field(string property) => status.ValueKind == JsonValueKind.Object &&
                    status.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()! : "";
                // An upstream error may quote credentials or endpoint details. Output fixed labels only.
                var message = Field("error_message");
                var labels = new[] { "400", "401", "403", "404", "413", "415", "429", "500", "502", "503", "timeout", "dns", "connect", "authentication", "header", "tls", "blocked", "invalid", "disabled", "permission", "destination", "retry" }
                    .Where(label => message.Contains(label, StringComparison.OrdinalIgnoreCase));
                Console.WriteLine($"Native {signal} attached={attached}, scripts={scripts.GetArrayLength()}, slugMatchesName={slugMatchesName}, enabled={target.GetProperty("enabled").GetBoolean()}, completed={Field("last_complete").Length > 0}, error={Field("last_error").Length > 0}, categories=[{string.Join(",", labels)}].");
            }
        }

        async Task<DashboardDeploymentSnapshot?> VerifyStateAsync(bool deployed, CancellationToken cancellation)
        {
            for (var retry = 0; ; retry++)
            {
                var expected = deployed ? 1 : 0;
                var matches = true;
                foreach (var name in new[] { app.Name, owner, ingest, traffic.Worker, traffic.Sink })
                {
                    var worker = await api.SendAsync(HttpMethod.Get, $"workers/scripts/{name}/settings", null, cancellation, allowNotFound: true);
                    matches &= (worker.ValueKind == JsonValueKind.Object) == deployed;
                }
                var deployedContainers = new Dictionary<string, JsonElement>();
                foreach (var name in new[] { owner, traffic.Container })
                {
                    var containers = await api.SendAsync(HttpMethod.Get, $"containers/applications?name={name}", null, cancellation);
                    var found = containers.EnumerateArray().Where(item => item.GetProperty("name").GetString() == name).ToArray();
                    matches &= found.Length == expected;
                    if (found.Length == 1) deployedContainers.Add(name, found[0]);
                }

                var applications = await FindOwnedAsync("access/apps?per_page=20", 20,
                    item => item.TryGetProperty("domain", out var domain) && domain.GetString() == browser, cancellation);
                matches &= applications.Count == expected;
                var exports = await FindOwnedAsync("workers/observability/destinations?perPage=50&orderBy=created&order=asc", 50,
                    item => item.GetProperty("name").GetString()?.StartsWith(destinations, StringComparison.Ordinal) == true, cancellation);
                foreach (var signal in new[] { "logs", "traces" })
                    matches &= exports.Count(item => item.GetProperty("name").GetString() == destinations + signal) == expected;

                if (matches)
                    return deployed ? DashboardDeploymentSnapshot.Read(applications.Single(),
                        deployedContainers[owner], deployedContainers[traffic.Container]) : null;
                if (retry >= 10)
                    throw new InvalidOperationException($"Unexpected Cloudflare ownership, resource count or state for {owner} (deployed={deployed}).");
                await Task.Delay(TimeSpan.FromSeconds(3), cancellation);
            }
        }

        async Task<List<JsonElement>> FindOwnedAsync(string endpoint, int pageSize, Func<JsonElement, bool> owned, CancellationToken cancellation)
        {
            var ownedItems = new List<JsonElement>();
            for (var page = 1; page <= 100; page++)
            {
                var items = await api.SendAsync(HttpMethod.Get, $"{endpoint}&page={page}", null, cancellation);
                ownedItems.AddRange(items.EnumerateArray().Where(owned));
                if (items.GetArrayLength() < pageSize) return ownedItems;
            }
            throw new InvalidOperationException("Refusing to operate without a complete inventory of the integration account.");
        }
    }

    private static string Hash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..24];

    private static string Required(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))
        ? Environment.GetEnvironmentVariable(name)!
        : throw new InvalidOperationException($"Set {name} in the isolated test environment.");
}

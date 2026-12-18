using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

internal sealed class DashboardAppHost : IDisposable
{
    public const string PackageVariable = "AVP_DASHBOARD_TEST_PACKAGE";
    private const string PackageName = "AvantiPoint.Aspire.Hosting.Cloudflare";
    private readonly DirectoryInfo workspace = Directory.CreateTempSubdirectory("aspire-dashboard-");
    private readonly DirectoryInfo root;
    public DashboardAppHost() => root = workspace.CreateSubdirectory("AppHost");
    public string DirectoryPath => root.FullName;
    public string Name { get; } = $"avpit-{Guid.NewGuid():N}";

    public async Task PrepareAsync(CancellationToken ct)
    {
        var package = Environment.GetEnvironmentVariable(PackageVariable);
        if (string.IsNullOrWhiteSpace(package) || !File.Exists(package))
            throw new InvalidOperationException("Supply a built Cloudflare hosting package through AVP_DASHBOARD_TEST_PACKAGE.");
        // Build repeatedly against the same git-height version without reusing a
        // previous package or keeping the original nupkg locked during CLI publish.
        var feed = workspace.CreateSubdirectory("feed");
        var snapshot = Path.Combine(feed.FullName, Path.GetFileName(package));
        File.Copy(Path.GetFullPath(package), snapshot);
        package = snapshot;
        using var archive = ZipFile.OpenRead(package);
        using var metadata = archive.GetEntry(PackageName + ".nuspec")?.Open()
            ?? throw new InvalidDataException("Unexpected NuGet package.");
        var version = XDocument.Load(metadata).Descendants().Single(x => x.Name.LocalName == "version").Value;
        await DashboardProbeApi.CreateAsync(workspace, ct);

        // Exercise public API and runtime content as a consumer outside this solution.
        var project = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement("OutputType", "Exe"),
                new XElement("TargetFramework", "net10.0"),
                new XElement("ImplicitUsings", "enable"),
                new XElement("RestoreAdditionalProjectSources", Path.GetDirectoryName(package))),
            new XElement("ItemGroup",
                new XElement("PackageReference", new XAttribute("Include", "Aspire.Hosting.AppHost"), new XAttribute("Version", "17.0.2")),
                new XElement("PackageReference", new XAttribute("Include", PackageName), new XAttribute("Version", $"[{version}]"))));
        project.Save(Path.Combine(root.FullName, "Probe.csproj"));
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "AppHost.cs"), """
            using AvantiPoint.Aspire.Hosting.Cloudflare;
            using Microsoft.Extensions.DependencyInjection;

            if (args.Contains("--verify-assets"))
            {
                var assembly = typeof(CloudflareDashboardExtensions).Assembly;
                foreach (var suffix in new[] { "Dashboard.Assets.worker.mjs", "Dashboard.Assets.ingestion.mjs",
                    "Dashboard.Assets.Dockerfile", "AvantiPoint.Aspire.Cloudflare.ResourceService.dll",
                    "AvantiPoint.Aspire.Cloudflare.ResourceService.runtimeconfig.json",
                    "AvantiPoint.Aspire.Cloudflare.ResourceService.deps.json", "Grpc.AspNetCore.Server.dll", "Google.Protobuf.dll" })
                {
                    var asset = assembly.GetManifestResourceNames().Single(n => n.EndsWith(suffix, StringComparison.Ordinal));
                    using var stream = assembly.GetManifestResourceStream(asset);
                    if (stream is null || stream.Length == 0) throw new InvalidOperationException($"Missing {suffix}");
                }
                Console.WriteLine("Verified Dashboard package assets.");
                return;
            }

            var builder = DistributedApplication.CreateBuilder(args);
            var name = Environment.GetEnvironmentVariable("AVP_FIXTURE_NAME") ?? throw new InvalidOperationException();
            var environment = builder.AddCloudflareEnvironment("isolated").WithDashboard(options =>
            {
                options.ApplicationName = name;
                options.EnvironmentName = "isolated";
                options.AccessMode = CloudflareDashboardAccessMode.ExplicitUsers;
                options.AllowedEmails = Environment.GetEnvironmentVariable("AVP_FIXTURE_EMAIL");
                options.Version = Environment.GetEnvironmentVariable("AVP_FIXTURE_VERSION");
                options.ExportWorkerTelemetry = true;
                options.AllowRestart = true;
                options.ForwardWorker = Environment.GetEnvironmentVariable("AVP_FIXTURE_FORWARD_WORKER");
            });
            environment.AddCloudflareWorker(name, "worker");
            builder.AddDotnetProject("api", "../Api/Api.csproj", options => options.ExcludeLaunchProfile = true)
                .WithHttpEndpoint()
                .PublishAsCloudflareContainer(environment, options =>
                {
                    options.WorkerName = name + "-api";
                    options.MaxInstances = 1;
                });
            if (Environment.GetEnvironmentVariable("AVP_FIXTURE_OFFLINE") == "1")
            {
                foreach (var client in new[] { "ICloudflareApiClient", "CloudflareDashboard", "DashboardRegistry" })
                    builder.Services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => new OfflineResponses());
            }
            else
            {
                foreach (var client in new[] { "ICloudflareApiClient", "CloudflareDashboard", "DashboardRegistry" })
                    builder.Services.AddHttpClient(client).AddHttpMessageHandler(() => new RequestDiagnostics());
            }
            builder.Build().Run();
            """, ct);
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "RequestDiagnostics.cs"), """
            internal sealed class RequestDiagnostics : DelegatingHandler
            {
                private static readonly object Gate = new();

                protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                {
                    var response = await base.SendAsync(request, ct);
                    if (Environment.GetEnvironmentVariable("AVP_FIXTURE_HTTP_EVENTS") is { Length: > 0 } file)
                    {
                        var path = request.RequestUri!.AbsolutePath;
                        var category = path switch
                        {
                            "/v1/logs" or "/v1/traces" => "receiver",
                            _ when path.Contains("/identity_providers") => "providers",
                            _ when path.Contains("/organizations") => "organization",
                            _ when path.Contains("/access/") => "access",
                            _ when path.Contains("/observability/destinations") => "exports",
                            _ when path.Contains("/rollouts/") => "rollouts",
                            _ when path.Contains("/containers/") => "containers",
                            _ when path.Contains("/workers/") => "workers",
                            _ when path.Contains("/tokens/verify") => "verify",
                            _ when path.Contains("/manifests/") => "registry",
                            _ => "other"
                        };
                        if (request.Method.Method is "GET" or "POST" or "PUT" or "PATCH" or "DELETE")
                        {
                            try
                            {
                                var detail = "";
                                if (!response.IsSuccessStatusCode && request.RequestUri.Host == "api.cloudflare.com")
                                {
                                    try
                                    {
                                        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                                        if (json.RootElement.TryGetProperty("errors", out var errors) &&
                                            errors.ValueKind == System.Text.Json.JsonValueKind.Array && errors.GetArrayLength() > 0)
                                        {
                                            var first = errors[0];
                                            if (first.TryGetProperty("code", out var code) && code.ValueKind == System.Text.Json.JsonValueKind.Number &&
                                                code.TryGetInt32(out var value) && value > 0)
                                                detail = $" code={value}";
                                            foreach (var field in new[] { "message", "detail" })
                                            if (first.TryGetProperty(field, out var message) && message.ValueKind == System.Text.Json.JsonValueKind.String)
                                            {
                                                // Never log a server message. It may include the supplied authentication header.
                                                var text = message.GetString()!;
                                                foreach (var marker in new[] { "preflight", "timeout", "timed out", "dataset", "header", "url", "invalid", "permission", "authentication", "validation", "destination", "limit", "unsupported", "forbidden", "failed to connect" })
                                                    if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                                                        detail += " " + marker;
                                            }
                                        }
                                    }
                                    catch (System.Text.Json.JsonException) { }
                                }
                                lock (Gate)
                                    File.AppendAllText(file, $"{request.Method.Method} {category} {(int)response.StatusCode}{detail}\n");
                            }
                            catch (IOException) { }
                            catch (UnauthorizedAccessException) { }
                        }
                    }
                    return response;
                }
            }
            """, ct);
        // Only the outbound account and registry transports are replaced. The installed
        // Aspire CLI, AppHost, pipeline, image verification and publishers all run normally.
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "OfflineResponses.cs"), """
            using System.Security.Cryptography;
            using System.Text.Json;

            internal sealed class OfflineResponses : HttpMessageHandler
            {
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                {
                    const string account = "11111111111111111111111111111111";
                    if (request.Method != HttpMethod.Get)
                        throw new InvalidOperationException("The package publish test must not modify cloud resources.");
                    var uri = request.RequestUri!;
                    var body = (uri.Host, uri.AbsolutePath) switch
                    {
                        ("api.cloudflare.com", "/client/v4/accounts/" + account + "/tokens/verify") =>
                            JsonSerializer.SerializeToUtf8Bytes(new { success = true, result = new { id = "test-token", status = "active" } }),
                        ("api.cloudflare.com", "/client/v4/accounts/" + account + "/workers/subdomain") =>
                            JsonSerializer.SerializeToUtf8Bytes(new { success = true, result = new { subdomain = "offline-test" } }),
                        ("mcr.microsoft.com", "/v2/aspire/dashboard/manifests/17.0.1") =>
                            JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                schemaVersion = 2, mediaType = "application/vnd.oci.image.index.v1+json",
                                manifests = new[] { new { platform = new { os = "linux", architecture = "amd64" }, digest = "sha256:" + new string('a', 64) } }
                            }),
                        _ => throw new InvalidOperationException($"Unexpected publish operation: {uri.Host}{uri.AbsolutePath}")
                    };
                    var response = new HttpResponseMessage { Content = new ByteArrayContent(body) };
                    response.Content.Headers.ContentType = new("application/json");
                    if (uri.Host == "mcr.microsoft.com")
                        response.Headers.Add("Docker-Content-Digest", "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body)));
                    return Task.FromResult(response);
                }
            }
            """, ct);
        var worker = root.CreateSubdirectory("worker");
        await File.WriteAllTextAsync(Path.Combine(worker.FullName, "wrangler.jsonc"), JsonSerializer.Serialize(new
        {
            name = Name, main = "worker.js", compatibility_date = "2026-10-01", workers_dev = true, preview_urls = false,
            observability = new
            {
                logs = new { enabled = true, head_sampling_rate = 1, invocation_logs = true },
                traces = new { enabled = true, head_sampling_rate = 1 }
            }
        }), ct);
        await File.WriteAllTextAsync(Path.Combine(worker.FullName, "worker.js"), """
            export default { fetch() { console.log("Dashboard isolated probe"); return new Response("Dashboard isolated probe"); } };
            """, ct);

        await RunAsync("dotnet", ["build", "Probe.csproj", "-c", "Release"], null, ct);
        var binary = Path.Combine(root.FullName, "bin", "Release", "net10.0");
        using var packed = archive.GetEntry($"lib/net10.0/{PackageName}.dll")!.Open();
        using var loaded = File.OpenRead(Path.Combine(binary, PackageName + ".dll"));
        if (!SHA256.HashData(packed).SequenceEqual(SHA256.HashData(loaded)))
            throw new InvalidOperationException("A different cached package was restored. Build a fresh package version or use an isolated NuGet cache.");
        var result = await RunAsync("dotnet", [Path.Combine(binary, "Probe.dll"), "--verify-assets"], null, ct);
        if (!result.Contains("Verified Dashboard package assets.", StringComparison.Ordinal))
            throw new InvalidOperationException("The standalone AppHost did not validate embedded resources.");
    }

    public async Task PublishOfflineAsync(CancellationToken ct)
    {
        const string account = "11111111111111111111111111111111";
        const string version = "17.0.1";
        const string token = "dummy-publish-token";
        var command = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var ingestion = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var owner = "aspire-" + Convert.ToHexStringLower(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{account}\n{Name}\nisolated")))[..24];
        await AspireAsync("publish", new Dictionary<string, string>
        {
            ["AVP_FIXTURE_OFFLINE"] = "1", ["AVP_FIXTURE_NAME"] = Name, ["AVP_FIXTURE_VERSION"] = version,
            ["AVP_FIXTURE_EMAIL"] = "dashboard@example.invalid",
            ["CLOUDFLARE_DASHBOARD_OTLP_KEY"] = ingestion, ["CLOUDFLARE_DASHBOARD_COMMAND_TOKEN"] = command,
            ["CLOUDFLARE_ACCOUNT_ID"] = account, ["CLOUDFLARE_API_TOKEN"] = token
        }, ct);
        await VerifyArtifactsAsync(owner, version, [token, command, ingestion], ct);
        var output = Path.Combine(root.FullName, "publish", owner);
        using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "wrangler.jsonc"), ct));
        var vars = config.RootElement.GetProperty("vars");
        if (vars.GetProperty("DASHBOARD_HOST").GetString() != $"{owner}.offline-test.workers.dev" ||
            vars.GetProperty("ACCESS_AUD").GetString() != "")
            throw new InvalidOperationException("Offline publish must produce an isolated, locked Dashboard.");
        using var inventory = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "resources.json"), ct));
        if (!inventory.RootElement.GetProperty("resources").EnumerateArray().Any(resource =>
            resource.GetProperty("name").GetString() == Name && resource.GetProperty("type").GetString() == "Worker"))
            throw new InvalidOperationException("Expected the AppHost Worker in the Dashboard inventory.");
        if (!File.Exists(Path.Combine(output, "resource-service", "AvantiPoint.Aspire.Cloudflare.ResourceService.dll")))
            throw new InvalidOperationException("The publish output is missing its Resource Service.");
    }

    public Task<string> DeployObserverAsync(string account, string token, CancellationToken ct)
        => RunAsync("wrangler", ["deploy", "--cwd", "sink"], new Dictionary<string, string>
        {
            ["CLOUDFLARE_ACCOUNT_ID"] = account, ["CLOUDFLARE_API_TOKEN"] = token
        }, ct);

    public Task<string> AspireAsync(string command, IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        List<string> args = [command, "--apphost", "Probe.csproj", "--output-path", "publish", "--environment", "Isolated",
            "--non-interactive", "--pipeline-log-level", "information"];
        if (command == "destroy") args.Add("--yes");
        return RunAsync("aspire", args, variables, ct);
    }

    private async Task<string> RunAsync(string executable, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? variables, CancellationToken ct)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (OperatingSystem.IsWindows() && executable is "aspire" or "wrangler")
        {
            info.FileName = "cmd.exe";
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(executable);
        }
        foreach (var argument in args) info.ArgumentList.Add(argument);
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("DASHBOARD_TEST_", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("CLOUDFLARE_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("CF_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment.Remove("AVP_FIXTURE_OFFLINE");
        info.Environment.Remove("AVP_FIXTURE_FORWARD_WORKER");
        info.Environment["NUGET_PACKAGES"] = Path.Combine(workspace.FullName, ".packages");
        // Do not leave MSBuild tasks or compiler extensions loaded from the private feed
        // in a persistent build server. Windows cannot delete a mapped assembly.
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["UseSharedCompilation"] = "false";
        if (variables is not null)
            foreach (var pair in variables) info.Environment[pair.Key] = pair.Value;
        var events = Path.Combine(workspace.FullName, $"requests-{Guid.NewGuid():N}.txt");
        if (executable == "aspire")
            info.Environment["AVP_FIXTURE_HTTP_EVENTS"] = events;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Cannot start {executable}.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }

        var data = await stdout;
        var diagnostic = await stderr;
        if (process.ExitCode != 0)
        {
            var command = args[0] switch
            {
                "deploy" or "destroy" or "publish" or "build" => $"{executable} {args[0]}",
                "containers" => "wrangler registry list",
                _ => "verify package assets"
            };
            throw new DashboardCliFailure(command, process.ExitCode, data, diagnostic,
                File.Exists(events) ? File.ReadLines(events) : []);
        }
        return executable == "wrangler" ? data : data + "\n" + diagnostic;
    }

    public async Task VerifyArtifactsAsync(string owner, string version, IEnumerable<string> secrets, CancellationToken ct)
    {
        var directory = Path.Combine(root.FullName, "publish", owner);
        var dockerfile = await File.ReadAllTextAsync(Path.Combine(directory, "Dockerfile"), ct);
        if (!dockerfile.Contains($":{version}@sha256:", StringComparison.Ordinal))
            throw new InvalidOperationException($"Expected a pinned Dashboard image at version {version}.");
        foreach (var file in new[] { "Dockerfile", "resources.json", "worker.mjs", "wrangler.jsonc", "ingestion/worker.mjs", "ingestion/wrangler.jsonc" })
        {
            var content = await File.ReadAllTextAsync(Path.Combine(directory, file), ct);
            if (secrets.Any(value => content.Contains(value, StringComparison.Ordinal)))
                throw new InvalidOperationException($"Deployment artifact {file} contains a test credential.");
        }
        await DashboardProbeApi.VerifyAsync(workspace, directory, Name, secrets, ct);
    }

    public async Task VerifyRegistryEmptyAsync(string owner, string account, string token, CancellationToken ct)
    {
        var environment = new Dictionary<string, string>
        {
            ["CLOUDFLARE_API_TOKEN"] = token, ["CLOUDFLARE_ACCOUNT_ID"] = account
        };
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var output = await RunAsync("wrangler", ["containers", "images", "list", "--json"], environment, ct);
            using var images = JsonDocument.Parse(output);
            if (!images.RootElement.EnumerateArray().Any(image => image.GetProperty("name").GetString() == owner
                && image.GetProperty("tags").GetArrayLength() != 0))
                return;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        throw new InvalidOperationException($"Unexpected Cloudflare registry tags for {owner}.");
    }

    public void Dispose()
    {
        // A CLI child may take a moment to release the last file handle on Windows.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                workspace.Delete(recursive: true);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 5 &&
                error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200 << attempt);
            }
        }
    }
}

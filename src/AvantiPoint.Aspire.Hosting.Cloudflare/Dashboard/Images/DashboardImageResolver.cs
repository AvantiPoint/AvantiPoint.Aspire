using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Aspire.Hosting;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Images;

/// <summary>Resolves stable Microsoft Dashboard images for Cloudflare's linux/amd64 runtime.</summary>
internal sealed class DashboardImageResolver(HttpClient httpClient)
{
    private const string Registry = "mcr.microsoft.com";
    private const string DockerIndex = "application/vnd.docker.distribution.manifest.list.v2+json";
    private const string OciIndex = "application/vnd.oci.image.index.v1+json";
    private static readonly string[] Repositories = ["aspire/dashboard", "dotnet/aspire-dashboard"];

    // Aspire's SDK selects Dashboard tooling from the resolved AppHost package.
    // A transitive Aspire.Hosting reference can be a different patch.
    internal static Assembly ResolveAppHostAssembly(Func<AssemblyName, Assembly> load)
    {
        try
        {
            return load(new AssemblyName("Aspire.Hosting.AppHost"));
        }
        catch (FileNotFoundException)
        {
            // The TypeScript integration host references Aspire.Hosting at sdk.version
            // and does not include the .NET AppHost package.
            return typeof(IDistributedApplicationBuilder).Assembly;
        }
    }

    private static string AppHostVersion =>
        ResolveAppHostAssembly(Assembly.Load).GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0]
        ?? throw new InvalidOperationException("Cannot determine the Aspire AppHost SDK version. Check the AppHost package version.");

    public async Task<DashboardImage> ResolveAsync(string? version, CancellationToken cancellationToken)
    {
        var requested = version ?? AppHostVersion;
        Version? servicingLine = null;
        if (requested != "latest-stable")
        {
            var exact = ParseStable(requested);
            if (exact is null || !IsCompatible(exact))
            {
                throw new InvalidOperationException("Unsupported Dashboard version. The Resource Service supports stable 13.6.x and 17.0.x images. Select an exact version such as 17.0.1 or latest-stable.");
            }

            foreach (var repo in Repositories)
            {
                if (await FindImageAsync(repo, requested, cancellationToken).ConfigureAwait(false) is { } image)
                {
                    return image;
                }
            }
            if (version is not null)
            {
                throw Unavailable(requested);
            }

            // Microsoft sometimes ships AppHost-only patches (e.g. 17.0.2). Only an implicit
            // selection can follow Microsoft's matching stable major.minor servicing line.
            servicingLine = exact;
        }

        var releases = new List<(string Repo, Version Version)>();
        foreach (var repo in Repositories)
        {
            using var response = await GetAsync(repo, "tags/list", cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                continue;
            }
            using var json = await ReadMetadataAsync(response, repo, cancellationToken).ConfigureAwait(false);
            if (!json.RootElement.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Invalid tag catalog returned by {Registry}/{repo}.");
            }
            foreach (var tag in tags.EnumerateArray())
            {
                if (tag.ValueKind == JsonValueKind.String && ParseStable(tag.GetString()!) is { } stable &&
                    (servicingLine is null || (stable.Major == servicingLine.Major && stable.Minor == servicingLine.Minor)))
                {
                    releases.Add((repo, stable));
                }
            }
        }

        var latest = releases.OrderByDescending(r => r.Version).FirstOrDefault();
        if (latest.Version is null)
        {
            throw Unavailable(requested);
        }
        if (!IsCompatible(latest.Version))
        {
            throw new InvalidOperationException($"Latest stable Dashboard {latest.Version} has an unverified Resource Service contract. Pin a supported 13.6.x or 17.0.x release or upgrade the Cloudflare integration.");
        }
        var selected = await FindImageAsync(latest.Repo, latest.Version.ToString(), cancellationToken).ConfigureAwait(false)
            ?? throw Unavailable(latest.Version.ToString());
        return servicingLine is null ? selected : selected with
        {
            Warning = $"Microsoft has no Dashboard image for Aspire AppHost SDK {requested}. Using compatible {selected.Version} from the same servicing line."
        };
    }

    private static Version? ParseStable(string value) =>
        Version.TryParse(value, out var version) && version.Build >= 0 && version.Revision < 0 && version.ToString() == value
            ? version : null;

    // Verified against Microsoft's src/Aspire.Hosting/Dashboard/proto/dashboard_service.proto.
    // 17.0 adds optional display/interaction fields to 13.6 without changing the RPCs.
    private static bool IsCompatible(Version version) =>
        version is { Major: 17, Minor: 0 } or { Major: 13, Minor: 6 };

    private static InvalidOperationException Unavailable(string version) =>
        new($"No official Dashboard image for {version} was found in {Registry}/aspire/dashboard or {Registry}/dotnet/aspire-dashboard. Check the Microsoft image catalog and select a published stable version.");

    private async Task<DashboardImage?> FindImageAsync(string repo, string tag, CancellationToken cancellationToken)
    {
        using var response = await GetAsync(repo, $"manifests/{tag}", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        using var metadata = await ReadMetadataAsync(response, repo, cancellationToken).ConfigureAwait(false);
        var index = metadata.RootElement;
        if (!index.TryGetProperty("schemaVersion", out var schema) || schema.GetRawText() != "2" ||
            !index.TryGetProperty("mediaType", out var type) || type.GetString() is not (OciIndex or DockerIndex) ||
            !index.TryGetProperty("manifests", out var manifests) || manifests.ValueKind != JsonValueKind.Array ||
            !manifests.EnumerateArray().Any(IsLinuxAmd64))
        {
            throw new InvalidOperationException($"The official Dashboard {repo}:{tag} does not provide a verified linux/amd64 image index. Select another stable version.");
        }

        // Hash the exact response bytes. Pin the index so Docker verifies the selected
        // platform descriptor and layers as well, including on non-amd64 build hosts.
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!response.Headers.TryGetValues("Docker-Content-Digest", out var reported) || !reported.SequenceEqual([digest]))
        {
            throw new InvalidOperationException($"The manifest digest from {Registry}/{repo}:{tag} is missing or invalid. Refusing to deploy an unverified Dashboard image.");
        }
        return new DashboardImage(tag, $"{Registry}/{repo}", digest);
    }

    private static bool IsLinuxAmd64(JsonElement descriptor) =>
        descriptor.TryGetProperty("platform", out var platform) &&
        platform.TryGetProperty("os", out var os) && os.GetString() == "linux" &&
        platform.TryGetProperty("architecture", out var architecture) && architecture.GetString() == "amd64" &&
        descriptor.TryGetProperty("digest", out var digest) && digest.GetString() is { Length: 71 } hash &&
        hash.StartsWith("sha256:", StringComparison.Ordinal) && hash.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static async Task<JsonDocument> ReadMetadataAsync(HttpResponseMessage response, string repo, CancellationToken cancellationToken)
    {
        try
        {
            await response.Content.LoadIntoBufferAsync(1024 * 1024, cancellationToken).ConfigureAwait(false);
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Malformed image metadata from {Registry}/{repo}.", ex);
        }
    }

    private async Task<HttpResponseMessage> GetAsync(string repo, string path, CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://{Registry}/v2/{repo}/{path}");
        for (var attempt = 0; ; attempt++)
        {
            var delay = TimeSpan.FromMilliseconds(300 << attempt);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd(path == "tags/list" ? "application/json" : $"{DockerIndex}, {OciIndex}");
            HttpResponseMessage response;
            try
            {
                response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < 2)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (response.RequestMessage?.RequestUri is { } effective && effective != uri)
            {
                response.Dispose();
                throw new InvalidOperationException("Unexpected registry redirect. Verify the Dashboard image directly against Microsoft Container Registry.");
            }
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound)
            {
                return response;
            }
            using (response)
            {
                var retry = response.Headers.RetryAfter;
                var wait = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? delay;
                if (attempt >= 2 || response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError) ||
                    wait > TimeSpan.FromSeconds(30))
                {
                    throw new HttpRequestException($"Cannot resolve the official Dashboard image at {uri} (HTTP {(int)response.StatusCode}). Check MCR availability and retry.", null, response.StatusCode);
                }
                delay = wait > TimeSpan.Zero ? wait : delay;
            }
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }
}

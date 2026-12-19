using System.Text.Json;
using AvantiPoint.Aspire.Hosting.Cloudflare.Cli;
using AvantiPoint.Aspire.Hosting.Cloudflare.Publishing;
using Microsoft.Extensions.Logging.Abstractions;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Deployment;

/// <summary>Removes only managed registry tags attributable to the owned Worker's versions.</summary>
internal sealed class DashboardImages(DashboardApiClient client, IWranglerCli wrangler, CloudflareDeployContext context)
{
    public async Task RemoveAsync(string workerName, string repositoryName, CancellationToken ct)
    {
        var account = $"accounts/{Uri.EscapeDataString(context.AccountId)}";
        var images = await RunAsync(["containers", "images", "list", "--json"], ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(images.StandardOutput);
        var tags = document.RootElement.EnumerateArray()
            .Where(item => item.GetProperty("name").GetString() == repositoryName)
            .SelectMany(item => item.GetProperty("tags").EnumerateArray())
            .Select(tag => tag.GetString())
            .OfType<string>()
            .Where(tag => tag.Length == 8 && tag.All(char.IsAsciiHexDigit))
            .ToHashSet(StringComparer.Ordinal);
        if (tags.Count == 0)
        {
            return;
        }

        var owned = new HashSet<string>(StringComparer.Ordinal);
        // Wrangler builds <container name>:<first UUID segment of the Worker version>.
        // Ignore any tag we cannot prove belongs to this deployment.
        const int pageSize = 50;
        for (var page = 1; page <= 100 && owned.Count < tags.Count; page++)
        {
            var versions = await client.SendAsync(HttpMethod.Get,
                $"{account}/workers/scripts/{workerName}/versions?page={page}&per_page={pageSize}", null, ct).ConfigureAwait(false);
            var items = versions.GetProperty("items");
            foreach (var version in items.EnumerateArray())
            {
                if (Guid.TryParse(version.GetProperty("id").GetString(), out var id))
                {
                    var tag = id.ToString("N")[..8];
                    if (tags.Contains(tag))
                    {
                        owned.Add(tag);
                    }
                }
            }
            if (items.GetArrayLength() < pageSize)
            {
                break;
            }
        }
        if (owned.Count == 0)
        {
            return;
        }

        // Preserve a repository that has been reused by any other application. A
        // digest reference can point to the same layers as a tag without naming it.
        var apps = await client.SendAsync(HttpMethod.Get, $"{account}/containers/applications", null, ct).ConfigureAwait(false);
        var repository = $"registry.cloudflare.com/{context.AccountId}/{repositoryName}";
        if (apps.EnumerateArray().Any(app =>
            app.TryGetProperty("configuration", out var config) && config.TryGetProperty("image", out var image) &&
            image.GetString() is { } reference && (reference.StartsWith(repository + ":", StringComparison.Ordinal) ||
                reference.StartsWith(repository + "@", StringComparison.Ordinal))))
        {
            return;
        }

        foreach (var tag in owned)
        {
            await RunAsync(["containers", "images", "delete", $"{repositoryName}:{tag}", "--skip-confirmation"], ct).ConfigureAwait(false);
        }
    }

    private async Task<CliResult> RunAsync(string[] arguments, CancellationToken ct)
    {
        try
        {
            return await wrangler.RunAsync(arguments, apiToken: context.ApiToken, accountId: context.AccountId,
                logger: NullLogger.Instance, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("Could not reconcile container image tags. Check Wrangler and Workers Containers Write permission, then retry destroy.");
        }
    }
}

using System.Text.RegularExpressions;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

internal static class DashboardTestDiagnostics
{
    // Never return substrings from a process log. Even seemingly ordinary CLI lines
    // can contain user identities, Worker secrets, or response bodies.
    private static readonly (string Marker, string Category)[] Markers =
    [
        ("ownership marker", "worker-ownership"),
        ("reconcile container image tags", "registry-cleanup"),
        ("workers.dev and preview", "preview-settings"),
        ("rollout was reverted", "rollout-reverted"),
        ("rollout has not completed", "rollout-timeout"),
        ("Access settings", "access-policy"),
        ("provider before deploying", "identity-provider"),
        ("Cloudflare Access", "access"),
        ("Could not verify Dashboard container", "container-readiness"),
        ("Could not verify Dashboard Worker", "worker-readiness"),
        ("HTTP 400", "bad-request"),
        ("HTTP 401", "unauthorized"),
        ("HTTP 403", "forbidden"),
        ("HTTP 409", "conflict"),
        ("HTTP 429", "rate-limited"),
        ("authentication error", "authentication"),
        ("preflight failed", "receiver-preflight"),
        ("wrangler delete", "wrangler-delete"),
        ("KV namespace", "kv-lookup"),
        ("asset namespace", "asset-cleanup"),
        ("does not exist", "missing-resource"),
        ("not found", "not-found"),
        ("invalid Dashboard API response", "invalid-response"),
        ("cannot verify", "verification"),
        ("refusing to", "refused"),
        ("failed to delete", "delete-failed"),
        ("permission denied", "permission-denied"),
        ("failed to solve", "docker-build"),
        ("failed to push", "image-push"),
        ("error NU", "nuget"),
        ("error CS", "compilation"),
        ("timed out", "timeout")
    ];

    public static string Describe(string stdout, string stderr, IEnumerable<string> events)
    {
        var labels = Markers.Where(m => stdout.Contains(m.Marker, StringComparison.OrdinalIgnoreCase)
            || stderr.Contains(m.Marker, StringComparison.OrdinalIgnoreCase)).Select(m => m.Category);
        var requests = events.Where(line => Regex.IsMatch(line,
            @"\A(?:GET|POST|PUT|PATCH|DELETE) (?:access|providers|organization|workers|containers|rollouts|exports|receiver|registry|verify|other) [1-5][0-9]{2}(?: code=[0-9]{1,10})?(?: (?:preflight|timeout|timed out|dataset|header|url|invalid|permission|authentication|validation|destination|limit|unsupported|forbidden|failed to connect))*\z"));
        return string.Join(", ", labels.Concat(requests.TakeLast(8)).DefaultIfEmpty("unclassified"));
    }

    public static async Task TryCleanupAsync(List<string> failures, string stage, int minutes,
        Func<CancellationToken, Task> action)
    {
        // A hung destroy must leave time for collector cleanup and independent checks.
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        try
        {
            await action(deadline.Token);
        }
        catch (Exception error)
        {
            var reason = error switch
            {
                DashboardCliFailure cli => cli.Message,
                OperationCanceledException => "timeout",
                _ => Describe(error.Message, "", [])
            };
            failures.Add($"{stage} ({reason})");
        }
    }
}

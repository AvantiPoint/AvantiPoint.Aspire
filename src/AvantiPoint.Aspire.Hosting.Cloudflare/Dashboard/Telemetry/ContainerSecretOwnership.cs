using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Telemetry;

/// <summary>
/// Wrangler preserves omitted secrets. Only retire bindings managed by this deployment, and
/// keep the marker through partial cleanup so a subsequent deployment can resume.
/// </summary>
internal sealed class ContainerSecretOwnership(string accountId, string workerName, string application, string environment)
{
    private static readonly string[] Managed = [ContainerTelemetry.IngestionSecret, ContainerTelemetry.RestartSecret];
    private readonly string _path = $"accounts/{Uri.EscapeDataString(accountId)}/workers/scripts/{Uri.EscapeDataString(workerName)}/secrets";
    private readonly string _marker = "ASPIRE_CF_OWNER_" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{accountId}\n{workerName}\n{application}\n{environment}")))[..32];
    private readonly List<string> _obsolete = [];

    internal bool OwnsBindings(JsonElement bindings)
    {
        var found = false;
        foreach (var binding in bindings.EnumerateArray())
        {
            if (!binding.TryGetProperty("name", out var key) || key.GetString() is not { } name ||
                !name.StartsWith("ASPIRE_CF_OWNER_", StringComparison.Ordinal))
                continue;
            if (found || name != _marker || !binding.TryGetProperty("type", out var type) || type.GetString() != "secret_text")
                return false;
            found = true;
        }
        return found;
    }

    public async Task<IReadOnlyDictionary<string, string>> PrepareAsync(
        DashboardApiClient client, IReadOnlyDictionary<string, string> next, CancellationToken ct)
    {
        var result = await client.SendAsync(HttpMethod.Get, _path, null, ct, allowNotFound: true).ConfigureAwait(false);
        if (result.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array))
            throw new InvalidOperationException("Cannot verify application Worker secret ownership.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (result.ValueKind == JsonValueKind.Array)
            foreach (var secret in result.EnumerateArray())
                if (secret.TryGetProperty("name", out var name) && name.GetString() is { } value)
                    names.Add(value);

        _obsolete.Clear();
        if (names.Any(name => name.StartsWith("ASPIRE_CF_OWNER_", StringComparison.Ordinal) && name != _marker))
            throw new InvalidOperationException("This Worker belongs to a different Dashboard deployment. Choose a distinct Worker name.");
        if (names.Contains(_marker))
        {
            foreach (var name in Managed)
                if (names.Contains(name) && !next.ContainsKey(name))
                    _obsolete.Add(name);
            if (next.Count == 0)
                _obsolete.Add(_marker);
        }
        else if (next.Count > 0 && Managed.Any(names.Contains))
        {
            throw new InvalidOperationException("This Worker already has an unmanaged Dashboard secret. Resolve the binding collision before deploying.");
        }
        return next.Count == 0 ? next : new Dictionary<string, string>(next) { [_marker] = "v1" };
    }

    public async Task CleanupAsync(DashboardApiClient client, CancellationToken ct)
    {
        foreach (var name in _obsolete)
            await client.SendAsync(HttpMethod.Delete, $"{_path}/{name}", null, ct, allowNotFound: true).ConfigureAwait(false);
    }
}

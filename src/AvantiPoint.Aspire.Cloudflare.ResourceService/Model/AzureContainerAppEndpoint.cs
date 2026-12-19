namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Model;

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

// Shared by the publisher and the running companion. Never combine an
// arbitrary absolute URI, network-path reference or query with a probe.
internal static class AzureContainerAppEndpoint
{
    public static bool IsHealthPath(string? path) =>
        path is { Length: <= 128 } &&
        Regex.IsMatch(path, @"\A/(?:[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)*)?\z");

    public static bool TryGetOrigin(string? value, [NotNullWhen(true)] out Uri? origin)
    {
        origin = null;
        if (value is not { Length: <= 266 } ||
            !Regex.IsMatch(value, @"\Ahttps://[A-Za-z0-9.-]+(?::443)?/?\z") ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length > 253 ||
            !uri.Host.EndsWith(".azurecontainerapps.io", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Split('.').Any(label => label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-'))
            return false;

        origin = uri;
        return true;
    }
}

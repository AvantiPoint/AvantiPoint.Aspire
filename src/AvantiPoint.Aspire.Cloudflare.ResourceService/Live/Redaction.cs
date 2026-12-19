namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

using System.Text.RegularExpressions;

internal static class Redaction
{
    // Drop the entire line when any credential pattern occurs. Partially masking a
    // key/value can leak the rest of a quoted, encoded or multi-component value.
    private static readonly Regex Sensitive = new(
        @"authorization|bearer\s|cookie|password|passwd|pwd\s*=|api[\W_]*key|token|connection[\W_]*string|secret|credential|access[\W_]*key|private[\W_]*key|client[\W_]*id|account[\W_]*id|signature|[a-z]+://[^\s]*[@?]|\?(?:[^\s]+)=|[A-Za-z0-9+/_=-]{32,}|[\u0000-\u001f\u007f\u202a-\u202e\u2066-\u2069]",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    public static string Scrub(string value) =>
        value.Length > 4096 || Sensitive.IsMatch(value) ? "[redacted]" : value;

    public static bool ContainsCredential(string value, LiveSettings settings) =>
        (!string.IsNullOrEmpty(settings.ReadToken) && value.Contains(settings.ReadToken, StringComparison.Ordinal)) ||
        (!string.IsNullOrEmpty(settings.CommandToken) && value.Contains(settings.CommandToken, StringComparison.Ordinal));

    public static string Scrub(string value, LiveSettings settings) =>
        ContainsCredential(value, settings) ? "[redacted]" : Scrub(value);
}

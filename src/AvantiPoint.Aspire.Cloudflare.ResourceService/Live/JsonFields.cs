namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

using System.Text.Json;

internal static class JsonFields
{
    public static JsonElement Field(this JsonElement element, string key)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    public static string? Text(this JsonElement element, string key)
        => element.Field(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}

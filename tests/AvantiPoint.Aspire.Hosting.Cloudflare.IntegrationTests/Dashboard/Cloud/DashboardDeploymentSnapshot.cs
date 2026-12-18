using System.Text.Json;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

/// <summary>Compare live Cloudflare identities, independently of the generated deployment artifacts.</summary>
internal sealed record DashboardDeploymentSnapshot(
    string AccessId,
    (Guid Id, string Namespace) Dashboard,
    (Guid Id, string Namespace) Api,
    string DashboardImage)
{
    public static DashboardDeploymentSnapshot Read(JsonElement access, JsonElement dashboard, JsonElement api)
    {
        static string Required(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
                ? text : throw new InvalidOperationException($"Cloudflare omitted the deployment field '{key}'.");

        static (Guid, string) Identity(JsonElement app) =>
            (Guid.Parse(Required(app, "id")), Required(app.GetProperty("durable_objects"), "namespace_id"));

        return new(Required(access, "id"), Identity(dashboard), Identity(api),
            Required(dashboard.GetProperty("configuration"), "image"));
    }

    public void VerifyContinuity(DashboardDeploymentSnapshot previous, bool upgrade)
    {
        if (AccessId != previous.AccessId || Dashboard != previous.Dashboard || Api != previous.Api)
            throw new InvalidOperationException("Redeployment replaced the Access app, a container application or a Durable Object namespace.");
        // Rebuilding the same version can also change the tag. Require a change only on upgrade.
        if (upgrade && DashboardImage == previous.DashboardImage)
            throw new InvalidOperationException("Cloudflare still reports the previous Dashboard container image after the upgrade.");
    }
}

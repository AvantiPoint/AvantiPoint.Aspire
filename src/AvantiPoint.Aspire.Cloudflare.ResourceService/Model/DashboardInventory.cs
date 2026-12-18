namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Model;

/// <summary>The bounded deployment model for one application and one Cloudflare environment.</summary>
internal sealed record DashboardInventory(string Application, string Environment, IReadOnlyList<DashboardResource> Resources);

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;

/// <summary>Only the deployed resource identity crosses the satellite integration boundary.
/// Never inspect a resource's arbitrary properties, configuration or connection string.</summary>
internal interface IDashboardMetadata
{
    (string Type, string? Id) Identity { get; }
}

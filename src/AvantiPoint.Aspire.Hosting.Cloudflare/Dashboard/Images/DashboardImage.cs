namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Images;

/// <summary>An immutable Microsoft Dashboard image, including any servicing-line resolution diagnostic.</summary>
internal sealed record DashboardImage(string Version, string Repository, string Digest, string? Warning = null)
{
    public string Reference => $"{Repository}:{Version}@{Digest}";
}

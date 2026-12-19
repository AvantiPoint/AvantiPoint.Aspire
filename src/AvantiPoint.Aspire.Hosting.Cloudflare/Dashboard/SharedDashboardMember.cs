using Aspire.Hosting.ApplicationModel;

namespace AvantiPoint.Aspire.Hosting.Cloudflare;

/// <summary>Explicit deployment membership. Endpoint expressions are resolved only after compute deployment.</summary>
internal sealed record SharedDashboardMember(IResource Environment, ReferenceExpression? PublicUrl, string? HealthPath) : IResourceAnnotation;

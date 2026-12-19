namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access;

/// <summary>Verified Access settings for the browser Worker. An empty email list means account membership only.</summary>
internal sealed record DashboardAccessBinding(string ApplicationId, string Issuer, string Audience, string[] Emails);

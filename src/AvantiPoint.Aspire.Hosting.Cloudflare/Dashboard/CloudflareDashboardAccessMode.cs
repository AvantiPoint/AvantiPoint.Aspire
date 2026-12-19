namespace AvantiPoint.Aspire.Hosting.Cloudflare;

/// <summary>Cloudflare Access identities allowed to open the deployed Dashboard.</summary>
public enum CloudflareDashboardAccessMode
{
    DeployerOnly,
    AccountMembers,
    ExplicitUsers,
}

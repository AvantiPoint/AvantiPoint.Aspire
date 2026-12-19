using System.Text.Json;
using static AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access.DashboardAccessProvisioner;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access;

/// <summary>Cloudflare ORs Include rules and ANDs Require rules. DeployerOnly must satisfy both.</summary>
internal sealed class DashboardAccessPolicy(string owner, string accountId, string idp,
    CloudflareDashboardAccessMode mode, string[] users)
{
    public static string Name(string owner) => $"Dashboard users {owner}";

    // An app-exclusive block policy doubles as a durable pending-revocation marker.
    // It cannot match the final allow policy, even on a fresh deployment runner.
    public object BlockDuringRevocation() => new
    {
        name = Name(owner),
        decision = "deny",
        precedence = 1,
        include = new[] { new { everyone = new { } } },
    };

    public bool IsBlocked(JsonElement policy) =>
        Field(policy, "name") == Name(owner) && Field(policy, "decision") == "deny" &&
        !Items(policy, "require").Any() && !Items(policy, "exclude").Any() &&
        Items(policy, "include").ToArray() is [var rule] &&
        rule.ValueKind == JsonValueKind.Object && rule.EnumerateObject().Count() == 1 &&
        rule.TryGetProperty("everyone", out var everyone) && everyone.ValueKind == JsonValueKind.Object &&
        !everyone.EnumerateObject().Any();

    public object ToRequest()
    {
        object membership = new { cloudflare_account_member = new { account_id = accountId } };
        object login = new { login_method = new { id = idp } };
        return new
        {
            name = Name(owner),
            decision = "allow",
            precedence = 1,
            include = mode == CloudflareDashboardAccessMode.AccountMembers
                ? [membership] : users.Select(email => (object)new { email = new { email } }).ToArray(),
            require = mode == CloudflareDashboardAccessMode.DeployerOnly
                ? new[] { login, membership } : [login],
        };
    }

    public bool Matches(JsonElement policy, string sessionDuration)
    {
        if (Field(policy, "name") != Name(owner) || Field(policy, "decision") != "allow"
            // An application policy can override the session lifetime set on its parent.
            || Field(policy, "session_duration") is { Length: > 0 } duration && duration != sessionDuration
            || Items(policy, "exclude").Any())
            return false;
        var include = Items(policy, "include").ToArray();
        var require = Items(policy, "require").ToArray();
        if (!require.Any(rule => MatchesRule(rule, "login_method", "id", idp)))
            return false;

        bool IsMember(JsonElement rule) => MatchesRule(rule, "cloudflare_account_member", "account_id", accountId);
        if (mode == CloudflareDashboardAccessMode.AccountMembers)
            return require.Length == 1 && include.Length == 1 && IsMember(include[0]);

        var emailsMatch = include.Length == users.Length
            && users.All(email => include.Any(rule => MatchesRule(rule, "email", "email", email)));
        return emailsMatch && (mode == CloudflareDashboardAccessMode.DeployerOnly
            ? require.Length == 2 && require.Any(IsMember)
            : require.Length == 1);
    }

    private static bool MatchesRule(JsonElement rule, string type, string key, string value) =>
        rule.EnumerateObject().Count() == 1 && rule.TryGetProperty(type, out var body)
            && string.Equals(Field(body, key), value, StringComparison.OrdinalIgnoreCase);
}

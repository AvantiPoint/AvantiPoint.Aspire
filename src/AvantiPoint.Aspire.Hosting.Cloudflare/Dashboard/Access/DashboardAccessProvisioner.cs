using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access;

/// <summary>
/// Owns one hostname-based self-hosted Access application with one application-exclusive
/// policy. Worker-level Access blocks WebSocket upgrades and cannot be used for Blazor.
/// </summary>
internal sealed class DashboardAccessProvisioner(DashboardApiClient client)
{
    public async Task<DashboardAccessBinding> EnsureAsync(string accountId, string owner, string hostname,
        CloudflareDashboardAccessMode mode, IReadOnlyList<string> emails, string sessionDuration,
        bool isCi, CancellationToken ct)
    {
        Validate(accountId, owner, hostname);
        if (!Regex.IsMatch(sessionDuration, "^[1-9][0-9]{0,5}[hms]$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Specify a positive Cloudflare Access session duration such as 8h or 30m.");

        var users = await ResolveUsersAsync(mode, emails, isCi, ct).ConfigureAwait(false);
        var access = $"accounts/{accountId}/access";
        var org = await client.SendAsync(HttpMethod.Get, $"{access}/organizations", null, ct, allowNotFound: true).ConfigureAwait(false);
        var team = Field(org, "auth_domain")?.ToLowerInvariant();
        if (team is null || !Regex.IsMatch(team, @"\A[a-z0-9][a-z0-9-]{0,62}\.cloudflareaccess\.com\z"))
            throw new InvalidOperationException("Configure a Cloudflare Zero Trust organization with a team domain before deploying the Dashboard.");

        var apps = await ListAsync($"{access}/apps", ct).ConfigureAwait(false);
        var existing = FindApplication(apps, owner, hostname);
        var policy = existing is null ? default : await GetOwnedPolicyAsync(access, existing, owner, ct).ConfigureAwait(false);
        var idp = await GetIdentityProviderAsync(access, apps, ct).ConfigureAwait(false);
        var desired = new DashboardAccessPolicy(owner, accountId, idp, mode, users);
        // Inline policy replacement is scoped to this app. Never edit a shared reusable policy.
        object Application(object inlinePolicy) => new
        {
            type = "self_hosted",
            name = AppName(owner),
            domain = hostname,
            session_duration = sessionDuration,
            allowed_idps = new[] { idp },
            auto_redirect_to_identity = true,
            allow_authenticate_via_warp = false,
            options_preflight_bypass = false,
            http_only_cookie_attribute = true,
            app_launcher_visible = false,
            policies = new[] { inlinePolicy },
        };

        if (existing is not null)
        {
            var path = $"{access}/apps/{existing}";
            var current = await client.SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
            if (Id(current) != existing || !Owned(current, owner, hostname))
                throw new InvalidOperationException("Refusing to update a Dashboard Access application whose owner or hostname has changed.");
            var settingsMatch = Matches(current, owner, hostname, idp, sessionDuration);
            if (settingsMatch && desired.Matches(policy, sessionDuration))
                return Binding(current, existing, team, users);

            async Task VerifyBlockAsync()
            {
                var app = await client.SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
                if (Id(app) != existing || !Matches(app, owner, hostname, idp, sessionDuration) ||
                    !desired.IsBlocked(await GetOwnedPolicyAsync(access, existing, owner, ct).ConfigureAwait(false)))
                    throw new InvalidOperationException("Could not confirm the Dashboard Access block during session revocation. Retry deployment.");
            }

            // Never commit the final allow policy before revoking previous sessions.
            // An interrupted update leaves the block in Cloudflare, so another runner
            // will resume revocation even if the deployment configuration changed.
            if (!settingsMatch || !desired.IsBlocked(policy))
            {
                var blocked = await client.SendAsync(HttpMethod.Put, path, Application(desired.BlockDuringRevocation()), ct).ConfigureAwait(false);
                if (Id(blocked) != existing)
                    throw new InvalidOperationException("The updated Access application ID differs from the managed application.");
                await VerifyBlockAsync().ConfigureAwait(false);
            }
            await client.SendAsync(HttpMethod.Post, $"{path}/revoke_tokens", null, ct).ConfigureAwait(false);
            await VerifyBlockAsync().ConfigureAwait(false);
        }

        var body = Application(desired.ToRequest());
        var result = existing is null
            ? await client.SendAsync(HttpMethod.Post, $"{access}/apps", body, ct).ConfigureAwait(false)
            : await client.SendAsync(HttpMethod.Put, $"{access}/apps/{existing}", body, ct).ConfigureAwait(false);
        var id = Id(result);
        if (existing is not null && id != existing)
            throw new InvalidOperationException("The updated Access application ID differs from the managed application.");

        // Verify the effective policy before providing any audience to the Worker.
        var saved = await client.SendAsync(HttpMethod.Get, $"{access}/apps/{id}", null, ct).ConfigureAwait(false);
        var savedPolicy = await GetOwnedPolicyAsync(access, id, owner, ct).ConfigureAwait(false);
        if (!Matches(saved, owner, hostname, idp, sessionDuration) || !desired.Matches(savedPolicy, sessionDuration))
            throw new InvalidOperationException("Cloudflare did not confirm the required Dashboard Access settings. Refusing to activate the Dashboard.");
        return Binding(saved, id, team, users);
    }

    public async Task DeleteAsync(string accountId, string owner, string hostname, CancellationToken ct)
    {
        Validate(accountId, owner, hostname);
        var access = $"accounts/{accountId}/access";
        var apps = await ListAsync($"{access}/apps", ct).ConfigureAwait(false);
        var id = FindApplication(apps, owner, hostname);
        if (id is null)
            return;

        var current = await client.SendAsync(HttpMethod.Get, $"{access}/apps/{id}", null, ct, allowNotFound: true).ConfigureAwait(false);
        if (current.ValueKind == JsonValueKind.Undefined)
            return;
        if (Id(current) != id || !Owned(current, owner, hostname))
            throw new InvalidOperationException("Refusing to delete a Dashboard Access application whose owner or hostname has changed.");
        await GetOwnedPolicyAsync(access, id, owner, ct).ConfigureAwait(false);
        await client.SendAsync(HttpMethod.Delete, $"{access}/apps/{id}", null, ct, allowNotFound: true).ConfigureAwait(false);
        // The Cloudflare IdP is organization-wide and may also be used by other applications.
    }

    private async Task<string[]> ResolveUsersAsync(CloudflareDashboardAccessMode mode,
        IReadOnlyList<string> emails, bool isCi, CancellationToken ct)
    {
        if (mode == CloudflareDashboardAccessMode.ExplicitUsers)
        {
            if (emails.Count == 0)
                throw new InvalidOperationException("ExplicitUsers requires at least one email address.");
            return emails.Select(Email).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        if (emails.Count != 0)
            throw new InvalidOperationException("Specify a Dashboard email list only with ExplicitUsers.");
        if (mode == CloudflareDashboardAccessMode.AccountMembers)
            return [];
        if (mode != CloudflareDashboardAccessMode.DeployerOnly)
            throw new InvalidOperationException("Unknown Dashboard access mode.");
        if (isCi)
            throw new InvalidOperationException("DeployerOnly requires an interactive deployment. Set ExplicitUsers or AccountMembers for CI.");

        try
        {
            var user = await client.SendAsync(HttpMethod.Get, "user", null, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(Field(user, "id")) && !Flag(user, "suspended"))
                return [Email(Field(user, "email"))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Do not include an API response, email or token in deployment logs.
        }
        throw new InvalidOperationException("DeployerOnly requires an active user token with User Details Read. For account tokens choose ExplicitUsers or AccountMembers.");
    }

    private async Task<string> GetIdentityProviderAsync(string access, List<JsonElement> apps, CancellationToken ct)
    {
        var path = $"{access}/identity_providers";
        var providers = await ListAsync(path, ct).ConfigureAwait(false);
        var cloudflare = providers.Where(p => Field(p, "type") == "cloudflare").OrderBy(Id, StringComparer.Ordinal).ToArray();
        if (cloudflare.Length > 0)
            return Id(cloudflare[0]);

        // Adding a login method can change the authentication options of unrelated apps
        // that inherit all identity providers. Leave that decision to their administrator.
        if (apps.Any(a => !Items(a, "allowed_idps").Any()))
            throw new InvalidOperationException("An existing Access application inherits all login methods. Have a Zero Trust administrator enable the Cloudflare identity provider before deploying.");
        var created = await client.SendAsync(HttpMethod.Post, path, new
        {
            type = "cloudflare",
            name = "Cloudflare",
            config = new { restrict_to_account_members = true },
        }, ct).ConfigureAwait(false);
        if (Field(created, "type") != "cloudflare")
            throw new InvalidOperationException("Cloudflare did not confirm the requested identity provider.");
        return Id(created);
    }

    private async Task<JsonElement> GetOwnedPolicyAsync(string access, string id, string owner, CancellationToken ct)
    {
        var policies = await ListAsync($"{access}/apps/{id}/policies", ct).ConfigureAwait(false);
        if (policies.Count != 1 || Field(policies[0], "name") != DashboardAccessPolicy.Name(owner))
            throw new InvalidOperationException("The Dashboard Access application has an unexpected policy. Refusing to change or remove it.");
        return policies[0];
    }

    private async Task<List<JsonElement>> ListAsync(string path, CancellationToken ct)
    {
        var result = new List<JsonElement>();
        const int pageSize = 20;
        for (var page = 1; page <= 500; page++)
        {
            var items = await client.SendAsync(HttpMethod.Get, $"{path}?page={page}&per_page={pageSize}", null, ct).ConfigureAwait(false);
            if (items.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Cloudflare did not return an Access resource list.");
            result.AddRange(items.EnumerateArray());
            if (items.GetArrayLength() < pageSize)
                return result;
        }
        throw new InvalidOperationException("Cloudflare Access pagination did not finish. Refusing to assume a resource is absent.");
    }

    private static string? FindApplication(List<JsonElement> apps, string owner, string hostname)
    {
        string? id = null;
        foreach (var app in apps)
        {
            if (Field(app, "name") == AppName(owner))
            {
                if (id is not null || !Owned(app, owner, hostname))
                    throw new InvalidOperationException("The managed Dashboard Access name is ambiguous or used for another hostname. Remove the old deployment before changing domains.");
                id = Id(app);
            }
            else if (Domains(app).Any(d => d.Split('/')[0].Equals(hostname, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("Another Access application already controls this Dashboard hostname or a path beneath it. Use a dedicated hostname.");
            }
        }
        return id;
    }

    private static IEnumerable<string> Domains(JsonElement app)
    {
        if (Field(app, "domain") is { } domain)
            yield return domain;
        foreach (var destination in Items(app, "destinations"))
            yield return Field(destination, "uri") ?? "";
        foreach (var item in Items(app, "self_hosted_domains"))
            yield return item.GetString() ?? "";
    }

    private static string AppName(string owner) => $"AvantiPoint Aspire Dashboard {owner}";

    private static bool Owned(JsonElement app, string owner, string hostname) =>
        Field(app, "name") == AppName(owner) && Field(app, "type") == "self_hosted"
        && Field(app, "domain") == hostname && Domains(app).All(d => d == hostname);

    private static bool Matches(JsonElement app, string owner, string hostname, string idp, string duration) =>
        Owned(app, owner, hostname) && Field(app, "session_duration") == duration
        && Items(app, "allowed_idps").Select(i => i.GetString()).SequenceEqual([idp])
        && !Flag(app, "options_preflight_bypass") && !Flag(app, "allow_authenticate_via_warp")
        && Flag(app, "auto_redirect_to_identity") && Flag(app, "http_only_cookie_attribute");

    private static DashboardAccessBinding Binding(JsonElement app, string id, string team, string[] users)
    {
        if (Id(app) != id || string.IsNullOrWhiteSpace(Field(app, "aud")))
            throw new InvalidOperationException("Missing or inconsistent Dashboard Access application identity.");
        return new(id, $"https://{team}", Field(app, "aud")!, users);
    }

    private static string Email(string? email)
    {
        if (!MailAddress.TryCreate(email, out var parsed) || parsed.Address != email
            || email.Contains('*') || email.Contains('?') || email.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Dashboard Access requires exact individual email addresses without wildcards.");
        return email.ToLowerInvariant();
    }

    private static string Id(JsonElement item) =>
        Field(item, "id") is { Length: > 0 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? id : throw new InvalidOperationException("Cloudflare Access returned an invalid resource ID.");

    private static void Validate(string accountId, string owner, string hostname)
    {
        if (string.IsNullOrEmpty(accountId) || !accountId.All(char.IsAsciiHexDigit)
            || string.IsNullOrEmpty(owner) || !owner.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            || Uri.CheckHostName(hostname) != UriHostNameType.Dns || !hostname.Contains('.') || hostname.EndsWith('.'))
            throw new InvalidOperationException("Invalid account, owner or Dashboard Access hostname.");
    }

    internal static string? Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    internal static IEnumerable<JsonElement> Items(JsonElement element, string key) =>
        element.TryGetProperty(key, out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];
}

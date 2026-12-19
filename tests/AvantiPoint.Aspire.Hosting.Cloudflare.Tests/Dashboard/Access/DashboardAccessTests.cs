using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard;
using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Access;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Access;

public sealed class DashboardAccessTests : IDisposable
{
    private const string Host = "test.example.workers.dev";
    private const string Owner = "app-123-production";
    private readonly AccessApiHandler _handler = new();
    private readonly HttpClient _client;
    private readonly DashboardAccessProvisioner _access;

    public DashboardAccessTests()
    {
        _client = new(_handler) { BaseAddress = new Uri("https://api.cloudflare.com/client/v4/") };
        _access = new(new DashboardApiClient(_client, "fake-deployment-token"));
    }

    public void Dispose() => _client.Dispose();

    private Task<DashboardAccessBinding> EnsureAsync(CloudflareDashboardAccessMode mode = CloudflareDashboardAccessMode.DeployerOnly,
        bool ci = false, string[]? emails = null, string hostname = Host) =>
        _access.EnsureAsync(AccessApiHandler.Account, Owner, hostname, mode, emails ?? [], "8h", ci, TestContext.Current.CancellationToken);

    private Task DeleteAsync() =>
        _access.DeleteAsync(AccessApiHandler.Account, Owner, Host, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Deployer_only_requires_account_membership_and_exact_identity_through_Cloudflare()
    {
        var binding = await EnsureAsync();
        Assert.Equal("https://team.cloudflareaccess.com", binding.Issuer);
        Assert.Equal("audience", binding.Audience);
        Assert.Equal(["admin@example.com"], binding.Emails);
        var app = _handler.App!;
        Assert.Equal(Host, app["domain"]!.GetValue<string>());
        Assert.Equal("8h", app["session_duration"]!.GetValue<string>());
        Assert.Equal("provider", app["allowed_idps"]![0]!.GetValue<string>());
        Assert.False(app["options_preflight_bypass"]!.GetValue<bool>());
        Assert.False(app["allow_authenticate_via_warp"]!.GetValue<bool>());
        var rule = Assert.Single(app["policies"]!.AsArray())!;
        Assert.Equal("allow", rule["decision"]!.GetValue<string>());
        Assert.Equal("admin@example.com", Assert.Single(rule["include"]!.AsArray())!["email"]!["email"]!.GetValue<string>());
        Assert.Equal("provider", rule["require"]![0]!["login_method"]!["id"]!.GetValue<string>());
        Assert.Equal(AccessApiHandler.Account, rule["require"]![1]!["cloudflare_account_member"]!["account_id"]!.GetValue<string>());
        Assert.DoesNotContain("fake-deployment-token", app.ToJsonString());
    }

    [Fact]
    public async Task Account_members_do_not_require_deployer_identity_or_email_list()
    {
        _handler.AccountToken = true;
        var binding = await EnsureAsync(CloudflareDashboardAccessMode.AccountMembers, ci: true);
        Assert.Empty(binding.Emails);
        Assert.Equal(0, _handler.UserRequests);
        var match = Assert.Single(_handler.App!["policies"]![0]!["include"]!.AsArray())!;
        Assert.Equal(AccessApiHandler.Account, match["cloudflare_account_member"]!["account_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Explicit_users_are_deduplicated_and_do_not_depend_on_the_token_owner()
    {
        _handler.AccountToken = true;
        var binding = await EnsureAsync(CloudflareDashboardAccessMode.ExplicitUsers, ci: true,
            emails: ["A@example.com", "a@example.com", "b@example.com"]);
        Assert.Equal(["a@example.com", "b@example.com"], binding.Emails);
        Assert.Equal(0, _handler.UserRequests);
        Assert.Equal(2, _handler.App!["policies"]![0]!["include"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deployer_only_fails_closed_in_CI_or_for_account_tokens(bool ci)
    {
        _handler.AccountToken = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync(ci: ci));
        Assert.Contains("DeployerOnly", error.Message);
        Assert.Empty(_handler.Writes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*@example.com")]
    [InlineData("Alice <alice@example.com>")]
    [InlineData("alice@example.com,bob@example.com")]
    public async Task Rejects_empty_or_non_exact_email_rules(string? user)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnsureAsync(CloudflareDashboardAccessMode.ExplicitUsers, emails: user is null ? [] : [user]));
        Assert.Empty(_handler.Writes);
    }

    [Fact]
    public async Task Refuses_untrusted_issuer_or_weakened_policy_readback()
    {
        _handler.TeamDomain = "team.cloudflareaccess.com.example.test";
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync());
        Assert.Empty(_handler.Writes);
        _handler.TeamDomain = "team.cloudflareaccess.com";
        _handler.SimulateMissingMembership = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync());
    }

    [Fact]
    public async Task Repeat_deploy_is_a_no_op_and_policy_changes_revoke_only_this_apps_sessions()
    {
        _handler.HasIdp = false;
        await EnsureAsync();
        await EnsureAsync();
        Assert.Equal(["POST identity_providers", "POST apps"], _handler.Writes);
        _handler.Writes.Clear();
        await EnsureAsync(CloudflareDashboardAccessMode.ExplicitUsers, emails: ["ops@example.com"]);
        Assert.Equal(["PUT apps/app", "POST apps/app/revoke_tokens", "PUT apps/app"], _handler.Writes);
        _handler.Writes.Clear();
        await DeleteAsync();
        await DeleteAsync();
        Assert.Equal(["DELETE apps/app"], _handler.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_fresh_runner_resumes_after_failed_revocation_or_failed_final_policy_write(bool failRevocation)
    {
        await EnsureAsync(CloudflareDashboardAccessMode.ExplicitUsers, emails: ["guest@example.com"]);
        _handler.Writes.Clear();
        _handler.FailRevocation = failRevocation;
        _handler.FailAllowUpdate = !failRevocation;

        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync(CloudflareDashboardAccessMode.AccountMembers));
        Assert.Equal(failRevocation ? 2 : 3, _handler.Writes.Count);
        var blocked = Assert.Single(_handler.App!["policies"]!.AsArray())!;
        Assert.Equal("deny", blocked["decision"]!.GetValue<string>());
        Assert.Empty(Assert.Single(blocked["include"]!.AsArray())!["everyone"]!.AsObject());
        Assert.Null(blocked["require"]);
        Assert.Null(blocked["exclude"]);

        _handler.FailRevocation = _handler.FailAllowUpdate = false;
        _handler.Writes.Clear();
        var retry = new DashboardAccessProvisioner(new DashboardApiClient(_client, "second-fake-token"));
        await retry.EnsureAsync(AccessApiHandler.Account, Owner, Host, CloudflareDashboardAccessMode.AccountMembers,
            [], "8h", true, TestContext.Current.CancellationToken);
        Assert.Equal(["POST apps/app/revoke_tokens", "PUT apps/app"], _handler.Writes);
        var saved = Assert.Single(_handler.App!["policies"]!.AsArray())!;
        Assert.Equal("allow", saved["decision"]!.GetValue<string>());
        Assert.Equal(AccessApiHandler.Account, saved["include"]![0]!["cloudflare_account_member"]!["account_id"]!.GetValue<string>());

        _handler.Writes.Clear();
        await EnsureAsync(CloudflareDashboardAccessMode.AccountMembers);
        Assert.Empty(_handler.Writes);
    }

    [Fact]
    public async Task Negative_revocation_envelope_keeps_the_block_even_on_http_accepted()
    {
        await EnsureAsync();
        _handler.Writes.Clear();
        _handler.RejectRevocation = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync(CloudflareDashboardAccessMode.AccountMembers));
        Assert.Equal(["PUT apps/app", "POST apps/app/revoke_tokens"], _handler.Writes);
        Assert.Equal("deny", _handler.App!["policies"]![0]!["decision"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unconfirmed_block_stops_update_before_revocation()
    {
        await EnsureAsync();
        _handler.Writes.Clear();
        _handler.WeakenBlock = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync(CloudflareDashboardAccessMode.AccountMembers));
        Assert.Equal(["PUT apps/app"], _handler.Writes);
    }

    [Fact]
    public async Task Ownership_change_during_revocation_prevents_final_allow_write()
    {
        await EnsureAsync();
        _handler.Writes.Clear();
        _handler.ChangeHostnameAfterRevocation = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync(CloudflareDashboardAccessMode.AccountMembers));
        Assert.Equal(["PUT apps/app", "POST apps/app/revoke_tokens"], _handler.Writes);
        Assert.Equal("deny", _handler.App!["policies"]![0]!["decision"]!.GetValue<string>());
    }

    [Fact]
    public async Task Refuses_to_overwrite_an_application_that_changed_since_listing()
    {
        await EnsureAsync();
        _handler.Writes.Clear();
        _handler.ChangeHostnameOnRead = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync());
        Assert.Empty(_handler.Writes);
    }

    [Fact]
    public async Task Removes_session_overrides_that_would_outlive_the_configured_lifetime()
    {
        await EnsureAsync();
        _handler.Writes.Clear();
        _handler.App!["policies"]![0]!["session_duration"] = "168h";
        await EnsureAsync();
        Assert.Equal(["PUT apps/app", "POST apps/app/revoke_tokens", "PUT apps/app"], _handler.Writes);
        Assert.Null(_handler.App!["policies"]![0]!["session_duration"]);
    }

    [Fact]
    public async Task Refuses_overlapping_paths_on_later_pages_and_never_modifies_foreign_applications()
    {
        for (var i = 0; i < 20; i++)
            _handler.Unmanaged.Add(new System.Text.Json.Nodes.JsonObject { ["domain"] = $"other-{i}.example.com" });
        _handler.Unmanaged.Add(new System.Text.Json.Nodes.JsonObject { ["domain"] = $"{Host}/_blazor" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => DeleteAsync());
        Assert.Empty(_handler.Writes);
    }

    [Fact]
    public async Task Refuses_to_broaden_existing_apps_login_methods_or_remove_altered_app()
    {
        _handler.HasIdp = false;
        _handler.Unmanaged.Add(new System.Text.Json.Nodes.JsonObject { ["domain"] = "other.example.org" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync());
        Assert.Empty(_handler.Writes);
        _handler.HasIdp = true;
        await EnsureAsync();
        _handler.Writes.Clear();
        _handler.App!["policies"]![0]!["name"] = "another-policy";
        await Assert.ThrowsAsync<InvalidOperationException>(() => DeleteAsync());
        Assert.Empty(_handler.Writes);
    }
}

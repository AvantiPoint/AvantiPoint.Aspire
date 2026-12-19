using System.Text.Json;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

public class DashboardDeploymentSnapshotTests
{
    private static DashboardDeploymentSnapshot Read(string image = "example/dashboard:first")
    {
        static JsonElement Container(string id, string ns, string tag) => JsonSerializer.SerializeToElement(new
        {
            id, durable_objects = new { namespace_id = ns }, configuration = new { image = tag }
        });
        return DashboardDeploymentSnapshot.Read(JsonSerializer.SerializeToElement(new { id = "access" }),
            Container("6c4f01af-4292-49ae-93d0-0231c4aaef3d", "dashboard", image),
            Container("caf76350-84c3-4c45-9c70-f31ce84336d4", "api", "example/api:build"));
    }

    [Fact]
    public void A_new_image_is_required_only_for_an_upgrade()
    {
        var before = Read();
        Read().VerifyContinuity(before, upgrade: false);
        Assert.Throws<InvalidOperationException>(() => Read().VerifyContinuity(before, upgrade: true));
        Read("example/dashboard:next").VerifyContinuity(before, upgrade: true);
        Assert.Throws<InvalidOperationException>(() => Read(" "));
    }

    [Fact]
    public void Inspection_rejects_stale_or_broadened_policies_without_logging_identities()
    {
        const string previous = "first@example.invalid";
        const string next = "second@example.invalid";
        static object Rule(string email) => new { email = new { email } };
        static object Policy(params object[] include) => new { decision = "allow", include };
        static JsonElement List(params object[] policies) => JsonSerializer.SerializeToElement(policies);

        var allowed = Policy(Rule(next));
        DashboardDeploymentSnapshot.VerifyAudience(List(allowed), next);
        foreach (var policies in new[]
        {
            List(), List(Policy(Rule(previous))), List(allowed, Policy(Rule(previous))),
            List(Policy(Rule(next), Rule(previous))), List(Policy(new { everyone = new { } })),
            List(new { decision = "deny", include = new[] { Rule(next) } })
        })
        {
            var error = Assert.Throws<InvalidOperationException>(() => DashboardDeploymentSnapshot.VerifyAudience(policies, next));
            Assert.DoesNotContain(previous, error.Message);
            Assert.DoesNotContain(next, error.Message);
        }
    }

    [Fact]
    public void Reject_replacements_even_when_names_and_image_look_correct()
    {
        var before = Read();
        var next = Read("example/dashboard:next");
        DashboardDeploymentSnapshot[] replacements =
        [
            next with { AccessId = "other" },
            next with { Dashboard = (Guid.NewGuid(), next.Dashboard.Namespace) },
            next with { Dashboard = (next.Dashboard.Id, "other") },
            next with { Api = (Guid.NewGuid(), next.Api.Namespace) },
            next with { Api = (next.Api.Id, "other") }
        ];
        foreach (var replacement in replacements)
            Assert.Throws<InvalidOperationException>(() => replacement.VerifyContinuity(before, upgrade: true));
    }
}

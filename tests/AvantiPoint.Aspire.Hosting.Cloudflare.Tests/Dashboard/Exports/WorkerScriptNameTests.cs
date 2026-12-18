using AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;
using Xunit;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Tests.Dashboard.Exports;

public class WorkerScriptNameTests
{
    [Fact]
    public void Resolves_redirected_configuration_instead_of_unrelated_original_name()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var deploy = directory.CreateSubdirectory(".wrangler/deploy");
            var generated = directory.CreateSubdirectory("dist");
            File.WriteAllText(Path.Join(directory.FullName, "wrangler.toml"), "name='original'");
            File.WriteAllText(Path.Join(generated.FullName, "wrangler.json"), """{"name":"generated"}""");
            var path = Path.Join(deploy.FullName, "config.json");
            File.WriteAllText(path, """{"configPath":"../../dist/wrangler.json"}""");
            Assert.Equal("generated", WorkerScriptName.Resolve(directory.FullName));
            File.WriteAllText(path, """{"configPath":"../../missing/wrangler.json"}""");
            Assert.Null(WorkerScriptName.Resolve(directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("wrangler.json", """{"name":"../different"}""")]
    [InlineData("wrangler.jsonc", """{"name":"worker","name":"duplicate"}""")]
    [InlineData("wrangler.toml", "[vars]\nname='unrelated'")]
    [InlineData("wrangler.toml", "name='unterminated\n[vars]\nsecret='private'")]
    public void Invalid_or_unresolvable_identity_is_unknown(string file, string value)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Join(directory.FullName, file), value);
            Assert.Null(WorkerScriptName.Resolve(directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

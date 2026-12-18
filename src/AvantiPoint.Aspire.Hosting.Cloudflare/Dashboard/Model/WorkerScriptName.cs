using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;

/// <summary>
/// Match the target of the pipeline's unqualified wrangler deploy. Never use the
/// Aspire resource name as a fallback: it can identify a different Worker.
/// </summary>
internal static class WorkerScriptName
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        AllowDuplicateProperties = false,
    };

    public static string? Resolve(string workerDirectory)
        => LoadConfiguration(workerDirectory)?["name"]?.GetValue<string>();

    internal static JsonObject? LoadConfiguration(string workerDirectory)
    {
        try
        {
            // Environment selection can replace the script name or add a suffix.
            // Do not target the default script when Wrangler has been redirected.
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLOUDFLARE_ENV")))
                return null;
            var root = Path.GetFullPath(workerDirectory);
            var redirect = Path.Join(root, ".wrangler", "deploy", "config.json");
            string path;
            if (File.Exists(redirect))
            {
                var relative = ReadJson(redirect)?["configPath"]?.GetValue<string>();
                if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative))
                    return null;
                path = Path.GetFullPath(relative, Path.GetDirectoryName(redirect)!);
                if (!Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return null;
            }
            else
            {
                var candidates = new[] { "wrangler.jsonc", "wrangler.json", "wrangler.toml" }
                    .Select(file => Path.Join(root, file)).Where(File.Exists).ToArray();
                if (candidates.Length != 1)
                    return null;
                path = candidates[0];
            }

            var config = Path.GetExtension(path) switch
            {
                ".toml" => JsonSerializer.SerializeToNode(TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path)))?.AsObject(),
                ".json" or ".jsonc" => ReadJson(path),
                _ => null,
            };
            if (config?["name"]?.GetValue<string>() is not { } name
                || !Regex.IsMatch(name, @"\A[a-z0-9_][a-z0-9_-]*\z", RegexOptions.CultureInvariant))
                return null;
            return config;
        }
        // A parser error may contain secrets from [vars] or an unrelated binding. Return
        // unknown identity instead of reporting raw inputs or matching an unrelated script.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return null;
        }
    }

    private static JsonObject? ReadJson(string path)
        => JsonNode.Parse(File.ReadAllText(path), documentOptions: DocumentOptions)?.AsObject();
}

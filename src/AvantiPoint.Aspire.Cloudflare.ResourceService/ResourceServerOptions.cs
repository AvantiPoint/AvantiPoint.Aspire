using System.Security.Cryptography;
using System.Text;
using Grpc.Core;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService;

internal sealed class ResourceServerOptions
{
    private readonly byte[] _apiKey;
    private readonly string[] _secrets;

    private ResourceServerOptions(string application, string environment, string key, string? readToken,
        string? commandToken, bool restart, TimeSpan pollingInterval)
    {
        _apiKey = Encoding.ASCII.GetBytes(key);
        _secrets = new[] { key, readToken, commandToken }.OfType<string>().Where(value => value.Length > 0).ToArray();
        Application = application;
        Environment = environment;
        AllowRestart = restart;
        PollingInterval = pollingInterval;
    }

    public string Application { get; }
    public string Environment { get; }
    public bool AllowRestart { get; }
    public TimeSpan PollingInterval { get; }

    public static ResourceServerOptions Read(IConfiguration configuration)
    {
        var key = configuration["Dashboard:ResourceServiceClient:ApiKey"];
        if (key is null || key.Length is < 32 or > 256 || key.Any(c => c is < '!' or > '~'))
            throw new InvalidOperationException("Resource Service requires a randomly generated Dashboard API key (32–256 printable ASCII characters).");

        var application = configuration["CF_DASHBOARD_APPLICATION"];
        var environment = configuration["CF_DASHBOARD_ENVIRONMENT"];
        if (string.IsNullOrWhiteSpace(application) || string.IsNullOrWhiteSpace(environment))
            throw new InvalidOperationException("The Resource Service requires an application and environment identity.");

        var readToken = configuration["CF_DASHBOARD_READ_TOKEN"];
        var commandToken = configuration["CF_DASHBOARD_COMMAND_TOKEN"];
        var restart = configuration.GetValue<bool>("CF_DASHBOARD_ALLOW_RESTART");
        if (key == readToken || key == commandToken ||
            (restart && (string.IsNullOrWhiteSpace(commandToken) || commandToken.Length < 32 || commandToken == readToken)))
            throw new InvalidOperationException("Use distinct Dashboard, read-only and restart credentials. Enabled restarts need a token of at least 32 characters.");

        var seconds = configuration.GetValue("CF_DASHBOARD_POLL_SECONDS", 60);
        if (seconds is < 5 or > 3600)
            throw new InvalidOperationException("Resource Service polling must be between 5 and 3600 seconds.");
        return new(application, environment, key, readToken, commandToken, restart, TimeSpan.FromSeconds(seconds));
    }

    public bool Authenticated(Metadata headers)
    {
        const string header = "x-resource-service-api-key";
        var entries = headers.GetAll(header).Take(2).ToArray();
        return entries.Length == 1 && CryptographicOperations.FixedTimeEquals(
            _apiKey, Encoding.ASCII.GetBytes(entries[0].Value));
    }

    public bool ContainsCredential(string value) =>
        _secrets.Any(secret => value.Contains(secret, StringComparison.Ordinal));
}

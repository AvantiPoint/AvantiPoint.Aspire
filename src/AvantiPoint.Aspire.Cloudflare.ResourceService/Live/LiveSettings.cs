namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

using System.Text.Json;
using System.Text.RegularExpressions;
using Model;

internal sealed class LiveSettings
{
    public DashboardInventory Inventory { get; }
    public string AccountId { get; }
    public string? ReadToken { get; }
    public string? CommandToken { get; }
    public TimeSpan Interval { get; }

    public LiveSettings(IConfiguration configuration)
        : this(configuration, ReadInventory(configuration["CF_DASHBOARD_INVENTORY_PATH"] ?? "/app/resources.json")) { }

    internal LiveSettings(IConfiguration configuration, DashboardInventory inventory)
    {
        // The image contains exactly one deployment. Never select an account or application
        // based on dashboard requests, resource names or user-provided query parameters.
        if (string.IsNullOrWhiteSpace(inventory.Application) || string.IsNullOrWhiteSpace(inventory.Environment) ||
            inventory.Application != configuration["CF_DASHBOARD_APPLICATION"] ||
            inventory.Environment != configuration["CF_DASHBOARD_ENVIRONMENT"] ||
            inventory.Resources is not { Count: <= 1000 } ||
            inventory.Resources.Any(r => string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.Type)) ||
            inventory.Resources.DistinctBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Count() != inventory.Resources.Count)
        {
            throw new InvalidDataException("Resource inventory does not identify a single matching deployment.");
        }
        Inventory = inventory;
        AccountId = configuration["CF_DASHBOARD_ACCOUNT_ID"] ?? "";
        ReadToken = configuration["CF_DASHBOARD_READ_TOKEN"];
        if (!string.IsNullOrWhiteSpace(ReadToken) && !Regex.IsMatch(AccountId, @"\A[0-9a-fA-F]{32}\z"))
            throw new InvalidDataException("A Cloudflare account identifier is required for live data.");

        var commandToken = configuration["CF_DASHBOARD_COMMAND_TOKEN"];
        if (configuration.GetValue<bool>("CF_DASHBOARD_ALLOW_RESTART") && commandToken is { Length: >= 32 } &&
            !string.IsNullOrWhiteSpace(commandToken) && commandToken != ReadToken)
            CommandToken = commandToken;
        Interval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("CF_DASHBOARD_POLL_SECONDS", 60), 5, 3600));
    }

    private static DashboardInventory ReadInventory(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Resource inventory exceeds the maximum size.");
        return JsonSerializer.Deserialize<DashboardInventory>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Resource inventory is missing.");
    }
}

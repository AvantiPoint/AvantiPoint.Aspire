using Aspire.DashboardService.Proto.V1;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Live;
using Grpc.Core;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService;

internal sealed class CloudflareDashboardService(IResourceSource source, ResourceServerOptions options,
    DashboardResourceMapper mapper, ILogger<CloudflareDashboardService> logger)
    : DashboardService.DashboardServiceBase
{
    public override Task<ApplicationInformationResponse> GetApplicationInformation(
        ApplicationInformationRequest request, ServerCallContext context)
    {
        logger.LogInformation("GetApplicationInformation received from authenticated Dashboard.");
        return Task.FromResult(new ApplicationInformationResponse
        {
            ApplicationName = $"{options.Application} ({options.Environment})",
            MinDashboardVersion = "13.6.0",
        });
    }

    public override async Task WatchResources(WatchResourcesRequest request,
        IServerStreamWriter<WatchResourcesUpdate> responseStream, ServerCallContext context)
    {
        var ct = context.CancellationToken;
        // Aspire requests a full snapshot on every subscription, including IsReconnect.
        var previous = await ReadResourcesAsync(ct);
        var initial = new InitialResourceData();
        initial.Resources.Add(previous.Values);
        initial.ResourceTypes.Add(previous.Values.Select(resource => resource.ResourceType)
            .Distinct(StringComparer.Ordinal).Select(type => new ResourceType { UniqueName = type }));
        await responseStream.WriteAsync(new() { InitialData = initial }, ct);
        logger.LogInformation("WatchResources sent {ResourceCount} resources to Dashboard.", initial.Resources.Count);

        using var timer = new PeriodicTimer(options.PollingInterval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            var current = await ReadResourcesAsync(ct);
            var changes = new WatchResourcesChanges();
            foreach (var (name, old) in previous)
            {
                if (!current.TryGetValue(name, out var next) || old.ResourceType != next.ResourceType)
                    changes.Value.Add(new WatchResourcesChange
                    {
                        Delete = new() { ResourceName = name, ResourceType = old.ResourceType },
                    });
            }
            foreach (var (name, resource) in current)
            {
                if (!previous.TryGetValue(name, out var old) || !resource.Equals(old))
                    changes.Value.Add(new WatchResourcesChange { Upsert = resource });
            }
            if (changes.Value.Count > 0)
                await responseStream.WriteAsync(new() { Changes = changes }, ct);
            previous = current;
        }
    }

    private async Task<Dictionary<string, Resource>> ReadResourcesAsync(CancellationToken cancellationToken)
    {
        var snapshot = await source.GetSnapshotAsync(cancellationToken);
        var names = snapshot.ToDictionary(resource => resource.Name, mapper.GetName, StringComparer.Ordinal);
        return snapshot.Select(resource => mapper.Map(resource, names))
            .ToDictionary(resource => resource.Name, StringComparer.OrdinalIgnoreCase);
    }

    public override async Task WatchResourceConsoleLogs(WatchResourceConsoleLogsRequest request,
        IServerStreamWriter<WatchResourceConsoleLogsUpdate> responseStream, ServerCallContext context)
    {
        var ct = context.CancellationToken;
        var resources = await source.GetSnapshotAsync(ct);
        var target = resources.SingleOrDefault(resource => mapper.GetName(resource) == request.ResourceName);
        if (target is null)
            throw new RpcException(new(StatusCode.NotFound, "Resource not present in this deployment."));

        await foreach (var line in source.WatchLogsAsync(target.Name, request.SuppressFollow, ct).WithCancellation(ct))
        {
            var content = mapper.Scrub(line.Content);
            var update = new WatchResourceConsoleLogsUpdate();
            update.LogLines.Add(new ConsoleLogLine
            {
                Text = $"{line.Timestamp.UtcDateTime:O} {content}",
                IsStdErr = line.IsError,
                // Dashboard deduplicates backlog/follow and reconnects by this stable sequence.
                LineNumber = line.Sequence,
            });
            await responseStream.WriteAsync(update, ct);
        }
    }

    public override async Task<ResourceCommandResponse> ExecuteResourceCommand(
        ResourceCommandRequest request, ServerCallContext context)
    {
        var ct = context.CancellationToken;
        if (options.AllowRestart && request.CommandName == "restart" && request.Arguments.Count == 0)
        {
            var resources = await source.GetSnapshotAsync(ct);
            var target = resources.SingleOrDefault(resource => mapper.GetName(resource) == request.ResourceName &&
                resource.Type == request.ResourceType);
            if (target is not null && mapper.CanRestart(target))
            {
                var success = await source.ExecuteAsync(target.Name, "restart", ct);
                return success
                    ? new() { Kind = ResourceCommandResponseKind.Succeeded }
                    : new() { Kind = ResourceCommandResponseKind.Failed, Message = "Cloudflare did not confirm the restart." };
            }
        }

        throw new RpcException(new(StatusCode.PermissionDenied, "Command not authorized for this deployment."));
    }

    // A deployed Dashboard must not expose an AppHost shell, interactive prompts or file uploads.
    // Keep its subscription channels open without advertising any terminals or interactions.
    public override async Task WatchTerminals(WatchTerminalsRequest request,
        IServerStreamWriter<WatchTerminalsUpdate> responseStream, ServerCallContext context)
    {
        await responseStream.WriteAsync(new() { Snapshot = new() }, context.CancellationToken);
        await Task.Delay(Timeout.Infinite, context.CancellationToken);
    }

    public override async Task WatchInteractions(IAsyncStreamReader<WatchInteractionsRequestUpdate> requestStream,
        IServerStreamWriter<WatchInteractionsResponseUpdate> responseStream, ServerCallContext context)
    {
        await context.WriteResponseHeadersAsync(new Metadata());
        if (await requestStream.MoveNext(context.CancellationToken))
        {
            // No prompts are issued by this service. Reject unsolicited interaction replies.
            throw new RpcException(new(StatusCode.PermissionDenied, "Interactive commands are disabled."));
        }
    }
}

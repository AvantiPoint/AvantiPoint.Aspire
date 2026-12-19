using System.Globalization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using AvantiPoint.Aspire.Cloudflare.ResourceService.Model;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Dashboard.Model;

/// <summary>Projects only the selected deployment, never the entire AppHost or its local process configuration.</summary>
internal static class DashboardInventoryBuilder
{
    public static async Task<DashboardInventory> BuildAsync(
        string application,
        string environmentName,
        CloudflareEnvironmentResource environment,
        DistributedApplicationModel model,
        DistributedApplicationExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        if (!executionContext.IsPublishMode)
            throw new InvalidOperationException("A Dashboard inventory must be generated from a publish model.");
        if (!IsIdentifier(application) || !IsIdentifier(environmentName) || !IsIdentifier(environment.Name))
            throw new InvalidOperationException("Use public application and environment identifiers in the Dashboard inventory.");

        // The Cloudflare pipeline deploys hand-authored Workers even though the Aspire
        // manifest excludes their local Wrangler executable.
        var members = model.Resources
            .Where(r => BelongsTo(r, environment))
            .ToHashSet<IResource>(ReferenceEqualityComparer.Instance);
        var resources = new List<DashboardResource> { new() { Name = environment.Name, Type = "Cloudflare" } };
        var cloudflareMembers = members.OrderBy(r => r.Name, StringComparer.Ordinal).ToArray();
        if (environment.SharedDashboard is { } shared)
        {
            foreach (var (applicationResource, member) in shared.Members.OrderBy(m => m.Key.Name, StringComparer.Ordinal))
            {
                var parent = member.Environment;
                if (!model.Resources.Contains(applicationResource) || !model.Resources.Contains(parent) ||
                    !IsIdentifier(applicationResource.Name) || !IsIdentifier(parent.Name) || !members.Add(applicationResource))
                    throw new InvalidOperationException("The shared Dashboard contains an invalid deployment member.");
                if (members.Add(parent))
                    resources.Add(new DashboardResource
                    {
                        Name = parent.Name, Type = "AzureContainerAppEnvironment", Properties = { ["provider"] = "Azure" }
                    });
                var app = new DashboardResource
                {
                    Name = applicationResource.Name, Type = "AzureContainerApp", Parent = parent.Name,
                    Properties = { ["provider"] = "Azure", ["service.name"] = applicationResource.Name }
                };
                if (member.HealthPath is not null) app.Properties["health.path"] = member.HealthPath;
                resources.Add(app);
            }
        }
        foreach (var resource in cloudflareMembers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsIdentifier(resource.Name))
                throw new InvalidOperationException("A deployed resource has an unsafe Dashboard identifier.");
            try
            {
                resources.Add(await DescribeAsync(resource, environment, members, executionContext, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // User-provided callbacks and parameter providers can include sensitive data in exception details.
                throw new InvalidOperationException($"Unable to build Dashboard metadata for '{resource.Name}'. Check its deployment annotations and callbacks.");
            }
        }
        // Dashboard joins native Worker telemetry by deployed script name. Reject
        // ambiguous keys at publish time instead of losing the whole gRPC stream.
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in resources)
        {
            var identity = entry.Type == "Worker" ? entry.CloudflareId ?? entry.Name : entry.Name;
            if (!identities.Add(identity))
                throw new InvalidOperationException("Dashboard resource names must be unique. Change the conflicting AppHost resource name or Wrangler Worker name.");
        }
        return new DashboardInventory(application, environmentName, resources);
    }

    private static bool BelongsTo(IResource resource, CloudflareEnvironmentResource environment)
    {
        if (resource is ParameterResource or CloudflareEnvironmentResource)
            return false;
        var targets = resource.Annotations.OfType<ICloudflareTargetAnnotation>().ToArray();
        return (resource is ICloudflareResource cloudflare
                ? ReferenceEquals(cloudflare.Environment, environment)
                : targets.Length > 0)
            && targets.All(t => ReferenceEquals(t.Environment, environment));
    }

    private static async Task<DashboardResource> DescribeAsync(
        IResource resource,
        CloudflareEnvironmentResource environment,
        HashSet<IResource> members,
        DistributedApplicationExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        var container = resource.Annotations.OfType<CloudflareContainerAnnotation>().LastOrDefault();
        var metadata = resource as IDashboardMetadata ?? resource.Annotations.OfType<IDashboardMetadata>().LastOrDefault();
        var (type, id) = resource switch
        {
            CloudflareWorkerResource worker => ("Worker", WorkerScriptName.Resolve(worker.WorkerDirectory)),
            _ when container is not null => ("Container", container.WorkerName),
            _ => metadata?.Identity ?? ("CloudflareResource", null)
        };

        var relationships = resource.Annotations.OfType<ResourceRelationshipAnnotation>().ToArray();
        var parent = (resource as IResourceWithParent)?.Parent
            ?? relationships.LastOrDefault(IsParent)?.Resource;
        var references = relationships.Where(r => !IsParent(r)).Select(r => r.Resource)
            .Concat(resource.Annotations.OfType<WaitAnnotation>().Select(w => w.Resource))
            .ToHashSet<IResource>(ReferenceEqualityComparer.Instance);

        var names = container?.PublishedBindingNames;
        if (container is { PublishedBindingNames: not null })
        {
            references.UnionWith(container.PublishedBindingReferences);
        }
        else if (resource is IResourceWithEnvironment)
        {
            // Read only unresolved keys and references. Never evaluate a connection string, parameter or expression.
            var context = new EnvironmentCallbackContext(executionContext, resource, cancellationToken: cancellationToken);
            foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                await callback.Callback(context).ConfigureAwait(false);
            }
            names = [.. context.EnvironmentVariables.Keys];
            references.UnionWith(BindingReferences(context.EnvironmentVariables.Values, environment));
        }

        var entry = new DashboardResource
        {
            Name = resource.Name,
            Type = type,
            CloudflareId = IsIdentifier(id) ? id : null,
            Parent = parent is not null && members.Contains(parent) && !ReferenceEquals(parent, resource) ? parent.Name : environment.Name,
            References = references.Where(r => members.Contains(r) && !ReferenceEquals(r, resource) && !ReferenceEquals(r, parent))
                .Select(r => r.Name).Order(StringComparer.Ordinal).ToArray(),
            EnvironmentVariableNames = (names ?? []).Where(IsIdentifier).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Properties = { ["provider"] = "Cloudflare", ["service.name"] = resource.Name }
        };
        if (resource is CloudflareWorkerResource && entry.CloudflareId is not null)
            entry.Properties["service.name"] = entry.CloudflareId;
        if (container is not null)
        {
            entry.Properties["port"] = container.Port.ToString(CultureInfo.InvariantCulture);
            entry.Properties["maxInstances"] = container.MaxInstances.ToString(CultureInfo.InvariantCulture);
            if (entry.CloudflareId is not null && IsIdentifier(container.ClassName))
            {
                entry.Properties["className"] = container.ClassName;
                // Wrangler's top-level default for an unnamed container is the lowercase Worker and Durable Object class.
                entry.Properties["containerApplication"] = $"{entry.CloudflareId}-{container.ClassName}".ToLowerInvariant();
                if (container.AllowsDashboardRestart)
                    entry.Properties["allowsRestart"] = "true";
            }
            // The generated Dockerfile binds this port inside the container, not on the public Worker.
            entry.InternalEndpoints["container"] = $"http://localhost:{container.Port}";
        }

        foreach (var domain in resource.Annotations.OfType<CustomDomainAnnotation>())
        {
            if (domain.HostnameExpression.ValueProviders.OfType<ParameterResource>().Any(p => p.Secret))
                continue;
            var host = await domain.GetHostnameAsync(cancellationToken).ConfigureAwait(false);
            if (IsIdentifier(host) && host.Contains('.') && Uri.CheckHostName(host) == UriHostNameType.Dns)
                entry.Endpoints[host] = $"https://{host}";
        }
        return entry;
    }

    internal static IReadOnlyList<IResource> BindingReferences(
        IEnumerable<object?> values, CloudflareEnvironmentResource environment)
    {
        var references = new HashSet<IResource>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var value in values)
            CollectReferences(value, references, seen);
        return references.Where(resource => BelongsTo(resource, environment)).ToArray();
    }

    private static void CollectReferences(object? value, HashSet<IResource> references, HashSet<object> seen)
    {
        if (value is null || !seen.Add(value))
            return;
        if (value is IResource resource)
            references.Add(resource);
        else if (value is IValueWithReferences expression)
            foreach (var reference in expression.References)
                CollectReferences(reference, references, seen);
    }

    private static bool IsParent(ResourceRelationshipAnnotation relationship) =>
        string.Equals(relationship.Type, "Parent", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= 253 } && value is not "." and not ".."
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        && !(value.StartsWith("eyJ", StringComparison.Ordinal) && value.Contains('.'))
        && !value.StartsWith("cfut_", StringComparison.OrdinalIgnoreCase)
        && !value.StartsWith("cfat_", StringComparison.OrdinalIgnoreCase)
        && !value.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase)
        && !(value.Length >= 20 && value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase));
}

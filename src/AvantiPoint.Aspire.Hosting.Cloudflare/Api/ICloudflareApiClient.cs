using AvantiPoint.Aspire.Hosting.Cloudflare.Api.Models;

namespace AvantiPoint.Aspire.Hosting.Cloudflare.Api;

/// <summary>
/// Thin typed wrapper over the Cloudflare REST API used by the hosting integration for
/// provisioning and validation. There is no official Cloudflare .NET SDK, so this calls
/// the REST API directly. The API token is passed per call because it is resolved from an
/// Aspire parameter at provision/deploy time.
/// </summary>
public interface ICloudflareApiClient
{
    /// <summary>Verifies a user-owned token and returns its status.</summary>
    Task<TokenVerifyResult> VerifyTokenAsync(string apiToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies a token for the specified account, accepting both account-owned and user-owned tokens.
    /// Custom clients implementing only the original method retain their user-token behavior.
    /// </summary>
    Task<TokenVerifyResult> VerifyTokenForAccountAsync(string apiToken, string accountId, CancellationToken cancellationToken = default)
        => VerifyTokenAsync(apiToken, cancellationToken);

    /// <summary>
    /// Creates an R2 bucket. Idempotent: if the bucket already exists it is returned as-is.
    /// </summary>
    Task<R2Bucket> CreateR2BucketAsync(string apiToken, string accountId, CreateR2BucketRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gets an R2 bucket, or <c>null</c> if it does not exist.</summary>
    Task<R2Bucket?> GetR2BucketAsync(string apiToken, string accountId, string bucketName, CancellationToken cancellationToken = default);

    /// <summary>Deletes an R2 bucket. No-op if it does not exist.</summary>
    Task DeleteR2BucketAsync(string apiToken, string accountId, string bucketName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Attaches a Worker to a custom domain (Workers custom domains). Cloudflare creates the DNS record
    /// and SSL certificate automatically. Idempotent.
    /// </summary>
    Task AttachWorkersCustomDomainAsync(string apiToken, string accountId, string zoneId, string hostname, string service, string environment = "production", CancellationToken cancellationToken = default);

    /// <summary>Adds a custom domain to a Pages project. Idempotent (existing domain is treated as success).</summary>
    Task AttachPagesDomainAsync(string apiToken, string accountId, string projectName, string hostname, CancellationToken cancellationToken = default);

    /// <summary>Creates or updates a proxied CNAME record in the zone (upsert by name).</summary>
    Task UpsertCnameRecordAsync(string apiToken, string zoneId, string name, string content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a D1 database. Idempotent: if a database with the same name already exists it is
    /// returned as-is (D1 would otherwise create a second database with the same name).
    /// </summary>
    Task<D1Database> CreateD1DatabaseAsync(string apiToken, string accountId, CreateD1DatabaseRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gets a D1 database by name, or <c>null</c> if none exists.</summary>
    Task<D1Database?> GetD1DatabaseByNameAsync(string apiToken, string accountId, string name, CancellationToken cancellationToken = default);

    /// <summary>Deletes a D1 database by its id. No-op if it does not exist.</summary>
    Task DeleteD1DatabaseAsync(string apiToken, string accountId, string databaseId, CancellationToken cancellationToken = default);

    /// <summary>Creates an AI Gateway. Idempotent: an existing gateway with the same id is returned as-is.</summary>
    Task<AIGateway> CreateAIGatewayAsync(string apiToken, string accountId, CreateAIGatewayRequest request, CancellationToken cancellationToken = default);

    /// <summary>Deletes an AI Gateway by id. No-op if it does not exist.</summary>
    Task DeleteAIGatewayAsync(string apiToken, string accountId, string gatewayId, CancellationToken cancellationToken = default);

    /// <summary>Creates a Vectorize index. Idempotent: an existing index with the same name is returned as-is.</summary>
    Task<VectorizeIndex> CreateVectorizeIndexAsync(string apiToken, string accountId, CreateVectorizeIndexRequest request, CancellationToken cancellationToken = default);

    /// <summary>Deletes a Vectorize index by name. No-op if it does not exist.</summary>
    Task DeleteVectorizeIndexAsync(string apiToken, string accountId, string indexName, CancellationToken cancellationToken = default);

    /// <summary>Creates a Workers KV namespace. Idempotent: an existing namespace with the same title is returned as-is.</summary>
    Task<KvNamespace> CreateKvNamespaceAsync(string apiToken, string accountId, CreateKvNamespaceRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gets a Workers KV namespace by title, or <c>null</c> if none exists.</summary>
    Task<KvNamespace?> GetKvNamespaceByTitleAsync(string apiToken, string accountId, string title, CancellationToken cancellationToken = default);

    /// <summary>Deletes a Workers KV namespace by id. No-op if it does not exist.</summary>
    Task DeleteKvNamespaceAsync(string apiToken, string accountId, string namespaceId, CancellationToken cancellationToken = default);

    /// <summary>Creates a Queue. Idempotent: an existing queue with the same name is returned as-is.</summary>
    Task<CloudflareQueue> CreateQueueAsync(string apiToken, string accountId, CreateQueueRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gets a Queue by name, or <c>null</c> if none exists.</summary>
    Task<CloudflareQueue?> GetQueueByNameAsync(string apiToken, string accountId, string queueName, CancellationToken cancellationToken = default);

    /// <summary>Deletes a Queue by id. No-op if it does not exist.</summary>
    Task DeleteQueueAsync(string apiToken, string accountId, string queueId, CancellationToken cancellationToken = default);

    /// <summary>Creates a Hyperdrive configuration. Idempotent: an existing config with the same name is updated.</summary>
    Task<HyperdriveConfig> CreateHyperdriveConfigAsync(string apiToken, string accountId, CreateHyperdriveConfigRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gets a Hyperdrive configuration by name, or <c>null</c> if none exists.</summary>
    Task<HyperdriveConfig?> GetHyperdriveConfigByNameAsync(string apiToken, string accountId, string name, CancellationToken cancellationToken = default);

    /// <summary>Deletes a Hyperdrive configuration by id. No-op if it does not exist.</summary>
    Task DeleteHyperdriveConfigAsync(string apiToken, string accountId, string configId, CancellationToken cancellationToken = default);
}

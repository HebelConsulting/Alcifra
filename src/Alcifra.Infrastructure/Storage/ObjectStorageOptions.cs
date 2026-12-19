namespace Alcifra.Infrastructure.Storage;

// Bound from the "ObjectStorage" configuration section — see ADR "Object storage client abstraction
// (foundation slice)". ServiceUrl points at whatever S3-compatible endpoint is configured for the
// deployment (self-hosted MinIO, AWS S3, etc. — see ADR "Document storage model"); Region is required by
// the AWS SDK's request-signing even against a non-AWS endpoint, so a placeholder like "us-east-1" is
// expected for MinIO.
public class ObjectStorageOptions
{
    // The endpoint the Api itself uses for server-side S3 calls (e.g. re-hashing the uploaded object at
    // finalize). In a split-network deployment (Docker Compose: the Api reaches MinIO at minio:9000, the
    // browser at localhost:9000) this is the internal address.
    public required string ServiceUrl { get; set; }

    // Optional: the endpoint used only to *sign presigned URLs*, which are handed to the browser and must
    // therefore point at an address the browser can reach. Falls back to ServiceUrl when unset — so
    // single-endpoint deployments (and every existing test) are unaffected. See ADR "Local development
    // Docker Compose stack".
    public string? PublicServiceUrl { get; set; }

    public required string Region { get; set; }

    // Legacy single shared bucket (the migration source under ADR "Per-tenant object-storage bucket") + the
    // default bucket-name prefix. No longer the operational bucket: each tenant's objects live in its own bucket
    // `{BucketPrefix}-{tenantId}`.
    public required string BucketName { get; set; }

    // The per-tenant bucket-name prefix (ADR "Per-tenant object-storage bucket") — a tenant's bucket is
    // `{BucketPrefix}-{tenantId}`. Falls back to BucketName when unset, so existing config needs no change
    // (BucketName "simplarchive" → buckets "simplarchive-{tenantId}").
    public string? BucketPrefix { get; set; }

    // Where existing objects may still be while they move to BucketPrefix's buckets (ADR 1000): a read that misses
    // the tenant's bucket falls back to `{LegacyBucketPrefix}-{tenantId}`, a delete removes from both, and
    // `alcifra storage migrate` copies across. Unset once the migration reports nothing left.
    public string? LegacyBucketPrefix { get; set; }

    public required string AccessKey { get; set; }

    public required string SecretKey { get; set; }

    // How many times the AWS SDK retries a transient S3 answer (5xx / throttling) before surfacing it. Unset keeps
    // the SDK's default; the test harness sets a higher count because SeaweedFS on a slow hosted runner can answer
    // 500 for a few seconds while it creates a bucket's first volume (2026-12-18, manual capture flake).
    public int? MaxErrorRetry { get; set; }
}

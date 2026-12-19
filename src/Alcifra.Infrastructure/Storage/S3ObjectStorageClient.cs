using System.Linq;
using Amazon.Runtime;
using Amazon.Runtime.Internal;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Storage;

// See ADR "Object storage client abstraction (foundation slice)". Talks to whatever S3-compatible
// endpoint ObjectStorageOptions points at via the AWS SDK — ForcePathStyle is required for
// non-AWS-hosted, self-signed-cert-free endpoints like MinIO, which don't support the SDK's default
// virtual-hosted-style bucket addressing.
public class S3ObjectStorageClient : IObjectStorageClient, IStoredMetadataProbe, ITenantBucketMigration
{
    // Two clients differing only in ServiceURL: _internalClient for the Api's own server-side calls
    // (GetObjectAsync), _presignClient for signing presigned URLs the browser uses. They're the same
    // instance unless PublicServiceUrl differs from ServiceUrl (a split-network deployment — see ADR
    // "Local development Docker Compose stack"). Presigning uses the client config's ServiceURL to build
    // the URL, so the host baked into a presigned URL is whichever client signs it.
    private readonly IAmazonS3 _internalClient;
    private readonly IAmazonS3 _presignClient;
    private readonly string _bucketPrefix;

    // Where existing objects may still be (ADR 1000): null outside a bucket migration. While set, a read that misses
    // falls back here, a delete removes from both, and a change to an object found only here moves it across first.
    private readonly string? _legacyBucketPrefix;
    private readonly bool _presignUseHttp;
    private readonly bool _internalPresignUseHttp;
    private readonly ILogger<S3ObjectStorageClient> _logger;

    /// <summary>
    /// Whether to REFUSE an object that is encrypted at rest — set when no encryption service is configured.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ADR 0818 makes a null <c>Encryption:ServiceUrl</c> "fully inert", and inert is right for a store
    /// holding plaintext. An installation whose store already holds CIPHERTEXT and then loses that setting is
    /// a different case: the encrypting decorator is never installed, so nothing looks at an object's
    /// <c>sa-wrapped-dek</c>, and the bytes are handed on as though they were the document.
    /// </para>
    /// <para>
    /// <b>Measured, and the symptom named nothing</b> (#1499). On 2026-09-30 three rolls of the dev stack
    /// without <c>ALCIFRA_COMPOSE</c> recreated the api from the base compose file alone, dropping the overlay
    /// carrying <c>Encryption__ServiceUrl</c>. For forty minutes a <c>Strict</c> tenant's documents were
    /// served as raw ciphertext at <b>200</b>, and the client said "Preview not supported" — which reads as a
    /// broken converter or a bad file, never as a setting that had vanished. Same shape as the retired
    /// <c>Encryption:Tenants</c> keys, which refuse to start for this reason; here the evidence is in the
    /// storage rather than the configuration.
    /// </para>
    /// <para>
    /// <b>Set to FALSE when the decorator is installed</b>, because the decorator legitimately reads
    /// ciphertext through this client — that is how it gets the bytes it decrypts.
    /// </para>
    /// </remarks>
    public bool RefuseEncryptedObjects { get; init; }

    public S3ObjectStorageClient(IOptions<ObjectStorageOptions> options, ILogger<S3ObjectStorageClient> logger)
    {
        _logger = logger;
        var value = options.Value;
        // Each tenant has its own bucket `{prefix}-{tenantId}` (ADR "Per-tenant object-storage bucket"); the
        // prefix falls back to the legacy BucketName so existing config is unchanged.
        _bucketPrefix = string.IsNullOrWhiteSpace(value.BucketPrefix) ? value.BucketName : value.BucketPrefix;

        // Fail fast on a prefix that cannot produce a valid bucket name, rather than per tenant at first
        // write. S3 caps a bucket name at 63 characters and a per-tenant name is `{prefix}-{tenantId:D}`,
        // where the GUID's :D form is always 36 — so the prefix has 63 - 1 - 36 = 26 to spend. A longer one
        // (the AWS installer once derived a 33-char "{name}-{account}" prefix) is accepted by SeaweedFS but
        // rejected by S3 with "The specified bucket is not valid", once per tenant, at provisioning time.
        // Turning that into a startup error that names the limit is the difference between a five-minute fix
        // and a stack that deploys green and fails only when someone creates their first repository.
        const int maxBucketPrefixLength = 63 - 1 - 36;
        if (_bucketPrefix.Length > maxBucketPrefixLength)
        {
            throw new InvalidOperationException(
                $"ObjectStorage bucket prefix '{_bucketPrefix}' is {_bucketPrefix.Length} characters; it must "
                + $"be at most {maxBucketPrefixLength} so a per-tenant bucket name stays within S3's "
                + "63-character limit.");
        }

        _legacyBucketPrefix = string.IsNullOrWhiteSpace(value.LegacyBucketPrefix) || value.LegacyBucketPrefix == _bucketPrefix
            ? null
            : value.LegacyBucketPrefix;

        var publicServiceUrl = string.IsNullOrWhiteSpace(value.PublicServiceUrl) ? value.ServiceUrl : value.PublicServiceUrl;
        _presignUseHttp = publicServiceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

        // The INTERNAL scheme, kept separately: a ciphertext address is fetched by a sidecar on this network
        // (ADR 0862), so it is signed for the internal endpoint — whose scheme can differ from the public
        // one, which is exactly the split ADR 0213 exists for.
        _internalPresignUseHttp = value.ServiceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

        _internalClient = CreateClient(value.ServiceUrl, value, logger);
        _presignClient = ReferenceEquals(publicServiceUrl, value.ServiceUrl) || publicServiceUrl == value.ServiceUrl
            ? _internalClient
            : CreateClient(publicServiceUrl, value, logger);
    }

    // The bucket an object key/prefix belongs to (ADR "Per-tenant object-storage bucket"). Every key/prefix is
    // tenant-scoped — `tenants/{tenantId}/...` (ObjectKeyBuilder, CheckoutStashKey, AuditWormArchiver, the intray
    // prefix, and derived artifacts inherit it) — so the tenant, and thus the bucket, is derived from the key with
    // no call-site changes. A non-tenant-scoped key is a programming error.
    private string BucketFor(string keyOrPrefix) => BucketForTenant(TenantOf(keyOrPrefix));

    // The legacy bucket of the same tenant while a migration is configured (ADR 1000), else null.
    private string? LegacyBucketFor(string keyOrPrefix) =>
        _legacyBucketPrefix is null ? null : LegacyBucketForTenant(TenantOf(keyOrPrefix));

    private static Guid TenantOf(string keyOrPrefix)
    {
        var root = Alcifra.Application.Abstractions.ObjectKeyPrefixes.Root;
        if (keyOrPrefix.StartsWith(root, StringComparison.Ordinal))
        {
            var rest = keyOrPrefix.AsSpan(root.Length);
            var slash = rest.IndexOf('/');
            var segment = slash >= 0 ? rest[..slash] : rest;
            if (Guid.TryParse(segment, out var tenantId))
            {
                return tenantId;
            }
        }

        throw new InvalidOperationException(
            $"Object key '{keyOrPrefix}' is not tenant-scoped (expected 'tenants/{{tenantId}}/...').");
    }

    public string BucketForTenant(Guid tenantId) => $"{_bucketPrefix}-{tenantId:D}";

    // The start-up step's bucket probes (TenantBucketStartup) go through the same traced client.
    internal Amazon.S3.IAmazonS3 InternalClient => _internalClient;

    private string LegacyBucketForTenant(Guid tenantId) => $"{_legacyBucketPrefix}-{tenantId:D}";

    public bool IsConfigured => _legacyBucketPrefix is not null;

    public async Task<TenantBucketMigrationBatch> MigrateBatchAsync(Guid tenantId, string? after, int limit, CancellationToken cancellationToken = default)
    {
        if (_legacyBucketPrefix is null)
        {
            return new TenantBucketMigrationBatch(0, 0, 0, 0, null, null);
        }

        if (after is null)
        {
            await EnsureTenantBucketAsync(tenantId, cancellationToken);
        }

        return await new TenantBucketMigration(_internalClient, BucketForTenant, LegacyBucketForTenant, _logger)
            .MigrateBatchAsync(tenantId, after, limit, cancellationToken);
    }

    // A read that misses the tenant's bucket tries the legacy one (ADR 1000). A miss costs one failed request and only
    // while a legacy prefix is configured; NoSuchBucket is a miss too, for a tenant whose bucket is not there yet.
    private async Task<T> ReadThroughAsync<T>(string objectKey, Func<string, Task<T>> read)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        try
        {
            return await read(BucketFor(objectKey));
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound && LegacyBucketFor(objectKey) is { } legacy)
        {
            return await read(legacy);
        }
    }

    // The bucket holding the object, for a call that cannot fall back after the fact: a presign makes no request, so a
    // HEAD decides. Without a migration, or when neither bucket holds it, the tenant's own bucket.
    private async Task<string> HoldingBucketAsync(string objectKey, CancellationToken cancellationToken)
    {
        var bucket = BucketFor(objectKey);
        if (LegacyBucketFor(objectKey) is not { } legacy
            || await TenantBucketMigration.ExistsAsync(_internalClient, bucket, objectKey, cancellationToken)
            || !await TenantBucketMigration.ExistsAsync(_internalClient, legacy, objectKey, cancellationToken))
        {
            return bucket;
        }

        return legacy;
    }

    // Before a change to an existing object (metadata, lock, compare-and-set): one still only in the legacy bucket is
    // moved across first, so every write lands in the tenant's bucket and the legacy copy is never the newer one.
    private async Task MoveAcrossFirstAsync(string objectKey, CancellationToken cancellationToken)
    {
        if (LegacyBucketFor(objectKey) is { } legacy
            && await TenantBucketMigration.ExistsAsync(_internalClient, legacy, objectKey, cancellationToken))
        {
            await TenantBucketMigration.CopyAcrossAsync(_internalClient, legacy, BucketFor(objectKey), objectKey, cancellationToken);
        }
    }

    public async Task EnsureTenantBucketAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var bucket = BucketForTenant(tenantId);

        // Idempotent: create only on a fresh bucket (object lock can only be enabled at creation). CORS is
        // (re)applied every call so the browser can PUT/GET presigned URLs directly against the tenant bucket.
        if (!await Amazon.S3.Util.AmazonS3Util.DoesS3BucketExistV2Async(_internalClient, bucket))
        {
            try
            {
                await _internalClient.PutBucketAsync(new PutBucketRequest { BucketName = bucket, ObjectLockEnabledForBucket = true }, cancellationToken);
            }
            catch (AmazonS3Exception e) when (e.ErrorCode == "BucketAlreadyOwnedByYou")
            {
                // The other app instance created it in between: both ensure every tenant's bucket at start (ADR 1000).
            }
        }

        await _internalClient.PutCORSConfigurationAsync(new PutCORSConfigurationRequest
        {
            BucketName = bucket,
            Configuration = new CORSConfiguration
            {
                Rules =
                [
                    new CORSRule
                    {
                        AllowedOrigins = ["*"],
                        AllowedMethods = ["GET", "PUT", "HEAD"],
                        AllowedHeaders = ["*"],
                    },
                ],
            },
        }, cancellationToken);

        // Durable ops tags (ADR "Per-tenant bucket policy knobs") — the tenant id (stable; the name is mutable, so
        // not tagged) + the application marker, for identifying/filtering buckets in an object-store console.
        await _internalClient.PutBucketTaggingAsync(new PutBucketTaggingRequest
        {
            BucketName = bucket,
            TagSet =
            [
                new Tag { Key = "tenant-id", Value = tenantId.ToString("D") },
                new Tag { Key = "application", Value = "alcifra" },
            ],
        }, cancellationToken);
    }

    public async Task SetBucketLifecycleAsync(Guid tenantId, int incompleteUploadCleanupDays, CancellationToken cancellationToken = default)
    {
        var bucket = BucketForTenant(tenantId);

        if (incompleteUploadCleanupDays <= 0)
        {
            // Disabled: remove any existing lifecycle configuration. A missing configuration is not an error.
            try
            {
                await _internalClient.DeleteLifecycleConfigurationAsync(new DeleteLifecycleConfigurationRequest { BucketName = bucket }, cancellationToken);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
            }

            return;
        }

        await _internalClient.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
        {
            BucketName = bucket,
            Configuration = new LifecycleConfiguration
            {
                Rules =
                [
                    new LifecycleRule
                    {
                        Id = "abort-incomplete-multipart-uploads",
                        Status = LifecycleRuleStatus.Enabled,
                        Filter = new LifecycleFilter { LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = string.Empty } },
                        AbortIncompleteMultipartUpload = new LifecycleRuleAbortIncompleteMultipartUpload { DaysAfterInitiation = incompleteUploadCleanupDays },
                    },
                ],
            },
        }, cancellationToken);
    }

    private static IAmazonS3 CreateClient(string serviceUrl, ObjectStorageOptions options, ILogger logger)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = serviceUrl,
            AuthenticationRegion = options.Region,
            ForcePathStyle = true,
            UseHttp = serviceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
        };
        if (options.MaxErrorRetry is { } maxErrorRetry)
        {
            config.MaxErrorRetry = maxErrorRetry;
        }

        return new TracedAmazonS3Client(
            new BasicAWSCredentials(options.AccessKey, options.SecretKey),
            config,
            logger);
    }

    // Installs the wire trace in the SDK's own pipeline (ADR 0626). Subclassing is the supported seam for this —
    // CustomizeRuntimePipeline is the only place a handler can be added to a client the SDK builds for us.
    private sealed class TracedAmazonS3Client : AmazonS3Client
    {
        private readonly ILogger _logger;

        public TracedAmazonS3Client(AWSCredentials credentials, AmazonS3Config config, ILogger logger)
            : base(credentials, config)
            => _logger = logger;

        protected override void CustomizeRuntimePipeline(RuntimePipeline pipeline)
        {
            base.CustomizeRuntimePipeline(pipeline);

            // After the SIGNER, which is the last handler before the request goes out. Anchoring earlier was
            // tried and measured: after the marshaller the endpoint is still unresolved and the resource path is
            // the TEMPLATE ("/{Key+}"), so the trace named neither the host nor the object — it described our
            // intent again, which is the one thing this handler exists not to do.
            //
            // The consequence is that the Authorization header IS present by the time we see the request. That
            // is precisely why the header list is a whitelist: at this position, a blacklist would be one SDK
            // release away from writing a signed credential into the log.
            pipeline.AddHandlerAfter<Signer>(new S3WireTraceHandler(() => _logger));
        }
    }

    public Task<Uri> GetPresignedUploadUrlAsync(string objectKey, TimeSpan expiry, CancellationToken cancellationToken = default)
        => GetPresignedUrlAsync(objectKey, HttpVerb.PUT, expiry, contentDisposition: null, contentType: null, cancellationToken);

    // This implementation never answers null — it always has a URL to give. The nullable return belongs to
    // the INTERFACE, where the encrypting decorator uses it to refuse on a strict tenant (#1376).
    public async Task<Uri?> GetPresignedDownloadUrlAsync(string objectKey, TimeSpan expiry, string? downloadFileName = null, string? contentType = null, CancellationToken cancellationToken = default)
        => await GetPresignedUrlAsync(objectKey, HttpVerb.GET, expiry, Disposition("attachment", downloadFileName), contentType, cancellationToken);

    public async Task<Uri?> GetPresignedPreviewUrlAsync(string objectKey, TimeSpan expiry, string? fileName = null, string? contentType = null, CancellationToken cancellationToken = default)
        => await GetPresignedUrlAsync(objectKey, HttpVerb.GET, expiry, Disposition("inline", fileName), contentType, cancellationToken);

    // The ciphertext address (ADR 0862). Signed INTERNALLY — the fetcher is a sidecar, and a URL signed for
    // the browser's hostname is one it cannot resolve. This implementation cannot tell ciphertext from
    // plaintext (it does not read the at-rest metadata); the DECORATOR enforces that, which is where the
    // wrapped-DEK metadata is already understood.
    public Task<Uri> GetPresignedCiphertextUrlAsync(string objectKey, TimeSpan expiry, CancellationToken cancellationToken = default)
        => GetPresignedUrlAsync(objectKey, HttpVerb.GET, expiry, contentDisposition: null, contentType: null,
            cancellationToken, signInternally: true);

    // Content-Disposition value for the response-content-disposition override. RFC 5987 filename* handles
    // spaces/unicode; NO space after the ';' — the SDK leaves a literal space unencoded in the query string,
    // producing a malformed URL (RFC 6266 allows it omitted). See ADR "Download filename from Short
    // Description". "attachment" forces a download; "inline" lets the browser render it (used for preview).
    private static string Disposition(string type, string? fileName)
        => string.IsNullOrWhiteSpace(fileName) ? type : $"{type};filename*=UTF-8''{Uri.EscapeDataString(fileName)}";

    private async Task<Uri> GetPresignedUrlAsync(
        string objectKey, HttpVerb verb, TimeSpan expiry, string? contentDisposition, string? contentType,
        CancellationToken cancellationToken, bool signInternally = false)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = verb == HttpVerb.GET ? await HoldingBucketAsync(objectKey, cancellationToken) : BucketFor(objectKey),
            Key = objectKey,
            Verb = verb,
            Expires = DateTime.UtcNow.Add(expiry),
            // GetPreSignedUrlRequest.Protocol defaults to HTTPS regardless of AmazonS3Config.UseHttp/
            // ServiceURL's own scheme — without setting it explicitly, a plain "http://" endpoint (e.g.
            // MinIO without TLS) still gets an "https://" presigned URL and fails to connect.
            Protocol = (signInternally ? _internalPresignUseHttp : _presignUseHttp)
                ? Protocol.HTTP
                : Protocol.HTTPS,
        };

        if (!string.IsNullOrWhiteSpace(contentDisposition))
        {
            request.ResponseHeaderOverrides.ContentDisposition = contentDisposition;
        }

        if (!string.IsNullOrWhiteSpace(contentType))
        {
            request.ResponseHeaderOverrides.ContentType = contentType;
        }

        var url = await (signInternally ? _internalClient : _presignClient).GetPreSignedURLAsync(request);
        var uri = new Uri(url);

        // The one seam whose far side we NEVER see. Every other storage call goes through this process, so the
        // pipeline trace records both halves; here we hand the caller an address and the transfer happens
        // browser↔store, invisible to us (ADR 0006 — the Api never proxies file bytes). If that transfer stalls,
        // this line is the only record that we ever issued the address at all, so it carries what identifies the
        // exchange: which object, which verb, which host, and until when the address is valid.
        //
        // The QUERY STRING IS NEVER LOGGED, and that is not a detail — a presigned URL's signature IS the
        // credential. Anyone holding this line's output must be unable to fetch the object with it. So the parts
        // are whitelisted individually rather than the URL being stripped of the parameters we happen to know
        // about, which would leak the day the SDK adds one.
        _logger.LogTrace(
            "Issued a presigned {Verb} address for {ObjectKey} in {Bucket} via {Scheme}://{Host}{Path}, valid until "
            + "{ExpiresAt:O} ({ExpirySeconds}s); disposition {HasDisposition}, content type {HasContentType}",
            verb,
            objectKey,
            request.BucketName,
            uri.Scheme,
            uri.Authority,
            uri.AbsolutePath,
            request.Expires,
            (long)expiry.TotalSeconds,
            contentDisposition is null ? "none" : "set",
            contentType ?? "none");

        return uri;
    }

    public async Task<Stream> GetObjectAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Getting object {ObjectKey} from storage.", objectKey);
        var response = await ReadThroughAsync(objectKey, bucket => _internalClient.GetObjectAsync(bucket, objectKey, cancellationToken));

        // FREE, because the response already carries the metadata — no second request. This is also the
        // DAMAGING direction: a server-side read feeds the finalizer's hash, the rendition, the text layout
        // and the search index, so ciphertext here becomes wrong data that persists, rather than a client
        // that merely cannot render what it was sent.
        RefuseEncrypted(objectKey, UserMetadata(response.Metadata));

        return response.ResponseStream;
    }

    public async Task<StoredObject> GetObjectWithMetadataAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Getting object {ObjectKey} with metadata from storage.", objectKey);
        var response = await ReadThroughAsync(objectKey, bucket => _internalClient.GetObjectAsync(bucket, objectKey, cancellationToken));
        return new StoredObject(response.ResponseStream, response.ContentLength, UserMetadata(response.Metadata));
    }

    public async Task<StoredObjectInfo> GetObjectInfoAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        var response = await ReadThroughAsync(objectKey, bucket => _internalClient.GetObjectMetadataAsync(bucket, objectKey, cancellationToken));
        var metadata = UserMetadata(response.Metadata);
        RefuseEncrypted(objectKey, metadata);
        return new StoredObjectInfo(response.ContentLength, response.Headers.ContentType, metadata);
    }

    /// <summary>
    /// The object's user metadata from one HEAD, WITHOUT the refusal above — null when nothing is stored there.
    /// </summary>
    /// <remarks>
    /// The presign guard's probe (#1843, ADR 0953). It decides about the object itself, and a refusal here would
    /// log this client's Error line for a refusal whose single line belongs to whoever decides its fate (an
    /// omitted link, or the 503 the exception handler logs).
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, string>?> MetadataAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await ReadThroughAsync(objectKey, bucket => _internalClient.GetObjectMetadataAsync(bucket, objectKey, cancellationToken));
            return UserMetadata(response.Metadata);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Refuses an at-rest-encrypted object when nothing in this process can unwrap its data key (#1499).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asked only where the metadata is ALREADY in hand — the two reads above — so it costs nothing. A
    /// PRESIGNED URL is not guarded HERE: presigning makes no request to the store (it is a local signature).
    /// The first version of this guard stopped at that, accepting that it "narrows the window, not closes it"
    /// — and the window was the preview, which handed ciphertext to the browser (#1843). The presigned reads
    /// are now refused by <see cref="EncryptedObjectPresignGuard"/>, which wraps this client when no service is
    /// configured and pays a HEAD per presigned read for it (ADR 0953).
    /// </para>
    /// <para>
    /// A WRITE is not refused either. An installation in this state must keep operating on the objects it can
    /// read, and refusing every write turns a misconfiguration into an outage. What it must not do is pretend
    /// an unreadable object is fine.
    /// </para>
    /// </remarks>
    private void RefuseEncrypted(string objectKey, IReadOnlyDictionary<string, string> metadata)
    {
        if (!RefuseEncryptedObjects
            || !AtRestMetadata.IsEncrypted(metadata))
        {
            return;
        }

        // Debug, not Error (#1859): the refusal is ONE line, written by whoever decides its fate — OmittableLinks
        // (a Warning, when a resource drops the link), the check-out listing (a Warning, when a row leaves "modified"
        // unstated), or ApiExceptionHandler (the 5xx it becomes). This layer only names the fact for the trace, the
        // same rule EncryptedObjectPresignGuard follows; the setting, not the object, is the problem, and the
        // deciding line says so.
        _logger.LogDebug(
            "Object {ObjectKey} is encrypted at rest ({Metadata} is present) but this installation has no "
            + "Encryption:ServiceUrl, so its data key cannot be unwrapped. The read is refused rather than "
            + "served as ciphertext; the caller reports it. Restore the encryption service configuration this "
            + "store was written under — reading or re-writing these objects without it corrupts them.",
            objectKey, AtRestMetadata.WrappedDekKey);

        throw new EncryptedObjectWithoutEncryptionServiceException(objectKey);
    }

    // The SDK's MetadataCollection reports keys WITH the x-amz-meta- wire prefix; strip it so callers
    // (the at-rest decorator above all) read the same names they wrote.
    private static Dictionary<string, string> UserMetadata(Amazon.S3.Model.MetadataCollection metadata)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in metadata.Keys)
        {
            result[key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase) ? key["x-amz-meta-".Length..] : key]
                = metadata[key];
        }

        return result;
    }

    public async Task<Stream> GetObjectRangeAsync(string objectKey, long from, long to, CancellationToken cancellationToken = default)
    {
        var response = await ReadThroughAsync(objectKey, bucket => _internalClient.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = objectKey,
            ByteRange = new ByteRange(from, to), // inclusive
        }, cancellationToken));
        return response.ResponseStream;
    }

    public async Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        try
        {
            await ReadThroughAsync(objectKey, bucket => _internalClient.GetObjectMetadataAsync(bucket, objectKey, cancellationToken));
            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task<long> GetObjectSizeAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        var metadata = await ReadThroughAsync(objectKey, bucket => _internalClient.GetObjectMetadataAsync(bucket, objectKey, cancellationToken));
        return metadata.ContentLength;
    }

    public Task PutObjectAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default) =>
        PutObjectAsync(objectKey, content, contentType, metadata: new Dictionary<string, string>(), cancellationToken);

    /// <summary>Compare-and-set overwrite — lease renewal and takeover (#1427).</summary>
    public async Task<bool> TryPutIfMatchAsync(string objectKey, string eTag, Stream content, string contentType,
        CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        await MoveAcrossFirstAsync(objectKey, cancellationToken);
        try
        {
            await _internalClient.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = BucketFor(objectKey),
                    Key = objectKey,
                    InputStream = content,
                    ContentType = contentType,
                    AutoCloseStream = false,
                    // The SDK wants the quoted form S3 returns; a caller holding a listing's ETag may have
                    // either, so normalise here rather than at four call sites.
                    IfMatch = eTag.StartsWith('"') ? eTag : $"\"{eTag}\"",
                },
                cancellationToken);

            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
        {
            // Somebody changed it since we looked: a renewal that lost its lease, or a takeover that lost the
            // race. Both are ordinary.
            return false;
        }
    }

    /// <summary>Conditional write — the storage-side claim the intray ingest sweep needs (#1427).</summary>
    /// <remarks>
    /// <c>If-None-Match: *</c> is the S3 precondition for "only if absent". The loser gets 412, which is the
    /// ORDINARY outcome here (another instance claimed the file), so it is translated to false rather than
    /// allowed to surface as an exception.
    /// </remarks>
    public async Task<bool> TryPutIfAbsentAsync(string objectKey, Stream content, string contentType,
        CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        _logger.LogDebug("Claiming object {ObjectKey} with a conditional write.", objectKey);

        // Absent means absent from BOTH buckets while a migration runs (ADR 1000): a claim still in the legacy bucket
        // is held.
        if (LegacyBucketFor(objectKey) is { } legacy
            && await TenantBucketMigration.ExistsAsync(_internalClient, legacy, objectKey, cancellationToken))
        {
            _logger.LogDebug("Object {ObjectKey} is already claimed (in the legacy bucket).", objectKey);
            return false;
        }

        try
        {
            await _internalClient.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = BucketFor(objectKey),
                    Key = objectKey,
                    InputStream = content,
                    ContentType = contentType,
                    AutoCloseStream = false,
                    IfNoneMatch = "*",
                },
                cancellationToken);

            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
        {
            // Somebody else holds the claim. Not an error: it is how exclusion reports itself.
            _logger.LogDebug("Object {ObjectKey} is already claimed by another instance.", objectKey);
            return false;
        }
    }

    public async Task PutObjectAsync(string objectKey, Stream content, string contentType,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        _logger.LogDebug("Putting object {ObjectKey} ({ContentType}) to storage.", objectKey, contentType);
        var request = new PutObjectRequest
        {
            BucketName = BucketFor(objectKey),
            Key = objectKey,
            InputStream = content,
            ContentType = contentType,
            AutoCloseStream = false,
        };
        foreach (var (key, value) in metadata)
        {
            request.Metadata[key] = value; // the SDK adds the x-amz-meta- wire prefix itself
        }

        await _internalClient.PutObjectAsync(request, cancellationToken);
    }

    public async Task<IReadOnlyList<StoredObjectVersion>> ListObjectVersionsAsync(string prefix, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        var versions = await ListObjectVersionsAsync(BucketFor(prefix), prefix, cancellationToken);
        if (LegacyBucketFor(prefix) is not { } legacy)
        {
            return versions;
        }

        // The legacy bucket's versions count too (ADR 1000): a WORM-locked one keeps its wrapped key until it may be
        // removed. Where the tenant's bucket holds the key, the legacy copy is no longer the latest of anything.
        var moved = versions.Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. versions,
            .. (await ListObjectVersionsAsync(legacy, prefix, cancellationToken))
                .Select(v => moved.Contains(v.Key) ? v with { IsLatest = false } : v),
        ];
    }

    private async Task<List<StoredObjectVersion>> ListObjectVersionsAsync(string bucket, string prefix, CancellationToken cancellationToken)
    {
        var versions = new List<StoredObjectVersion>();
        string? keyMarker = null;
        string? versionIdMarker = null;
        do
        {
            ListVersionsResponse response;
            try
            {
                response = await _internalClient.ListVersionsAsync(new ListVersionsRequest
                {
                    BucketName = bucket,
                    Prefix = prefix,
                    KeyMarker = keyMarker,
                    VersionIdMarker = versionIdMarker,
                }, cancellationToken);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound && LegacyBucketFor(prefix) is not null)
            {
                return versions; // during a migration either bucket may not exist (yet, or any more)
            }

            foreach (var version in response.Versions ?? [])
            {
                if (version.IsDeleteMarker == true)
                {
                    continue;
                }

                // A version's user metadata only comes from a HEAD of that VERSION — the listing carries
                // none. Costly per version, which is why only the retirement check walks versions.
                var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var head = await _internalClient.GetObjectMetadataAsync(new GetObjectMetadataRequest
                    {
                        BucketName = bucket,
                        Key = version.Key,
                        VersionId = version.VersionId,
                    }, cancellationToken);
                    metadata = UserMetadata(head.Metadata);
                }
                catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    continue; // vanished between listing and HEAD — not ours to worry about
                }

                versions.Add(new StoredObjectVersion(version.Key, version.VersionId, version.IsLatest ?? false, metadata));
            }

            keyMarker = response.IsTruncated == true ? response.NextKeyMarker : null;
            versionIdMarker = response.IsTruncated == true ? response.NextVersionIdMarker : null;
        }
        while (keyMarker is not null);

        return versions;
    }

    public async Task SetObjectMetadataAsync(string objectKey, IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        // A self-COPY with REPLACE is S3's way to change metadata in place; the Content-Type must be
        // restated or the REPLACE resets it.
        await MoveAcrossFirstAsync(objectKey, cancellationToken);
        var bucket = BucketFor(objectKey);
        var current = await _internalClient.GetObjectMetadataAsync(bucket, objectKey, cancellationToken);
        var request = new CopyObjectRequest
        {
            SourceBucket = bucket,
            SourceKey = objectKey,
            DestinationBucket = bucket,
            DestinationKey = objectKey,
            MetadataDirective = S3MetadataDirective.REPLACE,
            ContentType = current.Headers.ContentType,
        };
        foreach (var (key, value) in metadata)
        {
            request.Metadata[key] = value;
        }

        await _internalClient.CopyObjectAsync(request, cancellationToken);
    }

    public async Task<IReadOnlyList<StorageObject>> ListObjectsAsync(string prefix, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        var objects = await ListObjectsAsync(BucketFor(prefix), prefix, cancellationToken);
        if (LegacyBucketFor(prefix) is not { } legacy)
        {
            return objects;
        }

        // One listing of both buckets (ADR 1000); a key in both is the tenant's bucket's.
        var listed = objects.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. objects,
            .. (await ListObjectsAsync(legacy, prefix, cancellationToken)).Where(o => !listed.Contains(o.Key)),
        ];
    }

    private async Task<List<StorageObject>> ListObjectsAsync(string bucket, string prefix, CancellationToken cancellationToken)
    {
        var objects = new List<StorageObject>();
        string? continuationToken = null;

        do
        {
            ListObjectsV2Response response;
            try
            {
                response = await _internalClient.ListObjectsV2Async(
                    new ListObjectsV2Request { BucketName = bucket, Prefix = prefix, ContinuationToken = continuationToken },
                    cancellationToken);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound && LegacyBucketFor(prefix) is not null)
            {
                return objects; // during a migration either bucket may not exist (yet, or any more)
            }

            foreach (var s3Object in response.S3Objects ?? [])
            {
                objects.Add(new StorageObject(s3Object.Key, s3Object.Size ?? 0, s3Object.LastModified ?? default, s3Object.ETag));
            }

            continuationToken = response.IsTruncated == true ? response.NextContinuationToken : null;
        }
        while (continuationToken is not null);

        return objects;
    }

    public async Task CopyObjectAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        _logger.LogDebug("Copying object {SourceKey} to {DestinationKey} in storage.", sourceKey, destinationKey);
        await _internalClient.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = await HoldingBucketAsync(sourceKey, cancellationToken),
                SourceKey = sourceKey,
                DestinationBucket = BucketFor(destinationKey),
                DestinationKey = destinationKey,
            },
            cancellationToken);
    }

    public async Task DeleteObjectAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        _logger.LogDebug("Deleting object {ObjectKey} from storage.", objectKey);
        await _internalClient.DeleteObjectAsync(BucketFor(objectKey), objectKey, cancellationToken);

        // From BOTH buckets while a migration runs (ADR 1000), or the next migration run brings the object back.
        if (LegacyBucketFor(objectKey) is { } legacy)
        {
            await DeleteFromLegacyAsync(legacy, objectKey, () => _internalClient.DeleteObjectAsync(legacy, objectKey, cancellationToken));
        }
    }

    public async Task DeleteObjectForGoodAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        await TenantBucketMigration.DeleteAllVersionsAsync(_internalClient, BucketFor(objectKey), objectKey, cancellationToken);
        if (LegacyBucketFor(objectKey) is { } legacy)
        {
            await DeleteFromLegacyAsync(legacy, objectKey,
                () => TenantBucketMigration.DeleteAllVersionsAsync(_internalClient, legacy, objectKey, cancellationToken));
        }

        _logger.LogDebug("Deleted object {ObjectKey} for good.", objectKey);
    }

    // A legacy bucket that is not there has nothing to delete: a tenant provisioned after the prefix changed.
    private static async Task DeleteFromLegacyAsync(string legacy, string objectKey, Func<Task> delete)
    {
        try
        {
            await delete();
        }
        catch (AmazonS3Exception e) when (e.ErrorCode == "NoSuchBucket")
        {
        }
    }

    // ---- WORM / S3 Object Lock (ADR "WORM / immutable document versions") ----

    public async Task SetRetentionAsync(string objectKey, DateTimeOffset retainUntil, Alcifra.Domain.Tenants.WormLockMode mode, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        await MoveAcrossFirstAsync(objectKey, cancellationToken);
        await _internalClient.PutObjectRetentionAsync(new PutObjectRetentionRequest
        {
            BucketName = BucketFor(objectKey),
            Key = objectKey,
            Retention = new ObjectLockRetention
            {
                Mode = mode == Alcifra.Domain.Tenants.WormLockMode.Compliance
                    ? ObjectLockRetentionMode.Compliance
                    : ObjectLockRetentionMode.Governance,
                RetainUntilDate = retainUntil.UtcDateTime,
            },
        }, cancellationToken);
    }

    public async Task SetLegalHoldAsync(string objectKey, bool held, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        await MoveAcrossFirstAsync(objectKey, cancellationToken);
        await _internalClient.PutObjectLegalHoldAsync(new PutObjectLegalHoldRequest
        {
            BucketName = BucketFor(objectKey),
            Key = objectKey,
            LegalHold = new ObjectLockLegalHold
            {
                Status = held ? ObjectLockLegalHoldStatus.On : ObjectLockLegalHoldStatus.Off,
            },
        }, cancellationToken);
    }

    public async Task<ObjectLockStatus> GetLockStatusAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        using var storageTiming = Alcifra.Application.Abstractions.RequestPhaseTrace.MeasureStorage();
        // "No lock configuration" and "no such object" arrive as the SAME 404, and answering the second one
        // "unlocked" is the most consequential sentence this class can get wrong (ADR 0702). The stores disagree
        // about which shape they use — some send NoSuchObjectLockConfiguration, some a bare 404 — so the status
        // alone cannot separate them and NARROWING the predicate would turn genuinely unlocked objects into
        // failures on the stores that use the bare form. Asking whether the object exists is the only thing that
        // actually distinguishes the two.
        //
        // The cost lands only on the 404 path, which is already the exceptional one; a locked or configured
        // object never pays it.
        var seenNotFound = false;

        // The lock of the copy a read would be served (ADR 1000): where the object is still only in the legacy
        // bucket, that copy's lock is the one in force.
        var bucket = await HoldingBucketAsync(objectKey, cancellationToken);
        DateTimeOffset? retainUntil = null;
        try
        {
            var retention = await _internalClient.GetObjectRetentionAsync(new GetObjectRetentionRequest
            {
                BucketName = bucket,
                Key = objectKey,
            }, cancellationToken);
            if (retention.Retention?.RetainUntilDate is { } until)
            {
                retainUntil = new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc));
            }
        }
        catch (AmazonS3Exception e) when (IsNoLockConfiguration(e))
        {
            // No retention configuration on this object — leave retainUntil null.
            seenNotFound |= e.StatusCode == System.Net.HttpStatusCode.NotFound;
            WarnLockLookupSwallowed(objectKey, "retention", e);
        }

        var legalHold = false;
        try
        {
            var hold = await _internalClient.GetObjectLegalHoldAsync(new GetObjectLegalHoldRequest
            {
                BucketName = bucket,
                Key = objectKey,
            }, cancellationToken);
            legalHold = hold.LegalHold?.Status == ObjectLockLegalHoldStatus.On;
        }
        catch (AmazonS3Exception e) when (IsNoLockConfiguration(e))
        {
            // No legal hold on this object.
            seenNotFound |= e.StatusCode == System.Net.HttpStatusCode.NotFound;
            WarnLockLookupSwallowed(objectKey, "legal hold", e);
        }

        // Only when a 404 was actually seen: if the object is gone, say so rather than describing it as an
        // object that exists and happens to carry nothing.
        if (seenNotFound && !await ExistsAsync(objectKey, cancellationToken))
        {
            throw new StorageObjectNotFoundException(objectKey);
        }

        return new ObjectLockStatus(retainUntil, legalHold);
    }

    // A fall-through that the caller cannot see the reason for (ADR 0626). The answer we return —"no retention",
    // "no legal hold" — is indistinguishable from the answer for an object that genuinely has neither, and the
    // predicate below treats a bare 404 as "no lock configuration", which a MISSING OBJECT also produces. So a
    // lock question asked about an object that is not there is answered "unlocked", confidently and wrongly.
    //
    // Warning rather than Debug because nothing else surfaces it: the caller receives a well-formed answer and
    // has no way to tell it apart from the truth. The line names the switch, because an administrator who reads
    // "swallowed" still has to guess which knob shows them the exchange.
    private void WarnLockLookupSwallowed(string objectKey, string lookup, AmazonS3Exception e) =>
        _logger.LogWarning(
            "Object storage answered {StatusCode}/{ErrorCode} to the {Lookup} lookup for {ObjectKey}; treating it "
            + "as \"not set\" unless the object turns out to be absent, which this status cannot distinguish on "
            + "its own. Enable Trace on {TraceSource} to see the exchange.",
            (int)e.StatusCode,
            e.ErrorCode ?? "(none)",
            lookup,
            objectKey,
            typeof(S3ObjectStorageClient).FullName);

    // A "does this object have a lock?" GET returns an error when the object has no such configuration yet.
    // S3/MinIO signal it inconsistently — a 404, or a 4xx with ErrorCode NoSuchObjectLockConfiguration, or a
    // MinIO message like "The specified object does not have a ObjectLock configuration". All mean "no lock".
    internal static bool IsNoLockConfiguration(AmazonS3Exception e) =>
        e.StatusCode == System.Net.HttpStatusCode.NotFound
        || string.Equals(e.ErrorCode, "NoSuchObjectLockConfiguration", StringComparison.OrdinalIgnoreCase)
        || (e.Message?.Contains("ObjectLock configuration", StringComparison.OrdinalIgnoreCase) ?? false);
}

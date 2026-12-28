using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Diagnostics;

/// <summary>Somebody other than a platform administrator asked for the process-wide metadata cache counters.</summary>
public sealed class MetadataCachePlatformOnlyException()
    : MetadataCacheException(
        "METADATA_CACHE_PLATFORM_ONLY",
        StatusCodes.Status403Forbidden,
        "Only a platform administrator reads the metadata cache counters.");

using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Diagnostics;

/// <summary>The caller's stored entries are at the per-user cap (#2684, ADR 1146): the upload is refused, not trimmed —
/// silently dropping the tail would hide exactly the lines somebody switched collection on to see.</summary>
public sealed class ClientDiagnosticsQuotaExceededException(int cap)
    : ClientDiagnosticsException(
        "CLIENT_DIAGNOSTICS_QUOTA_EXCEEDED",
        StatusCodes.Status409Conflict,
        $"You already have {cap} stored diagnostic entries, the per-user cap. Nothing more is accepted until the retention sweep trims them.");

using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Diagnostics;

/// <summary>An upload batch exceeds the agreed count or size (#2684, ADR 1146).</summary>
public sealed class ClientDiagnosticsBatchRejectedException(string reason)
    : ClientDiagnosticsException(
        "CLIENT_DIAGNOSTICS_BATCH_REJECTED",
        StatusCodes.Status413PayloadTooLarge,
        $"The upload was refused: {reason}. Send smaller batches — the limits are advertised by the client-diagnostics resource.");

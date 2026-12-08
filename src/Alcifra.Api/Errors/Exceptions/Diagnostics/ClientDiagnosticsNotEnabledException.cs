using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Diagnostics;

/// <summary>An upload arrived for a caller whose effective level is Off (#2684, ADR 1146).</summary>
public sealed class ClientDiagnosticsNotEnabledException()
    : ClientDiagnosticsException(
        "CLIENT_DIAGNOSTICS_NOT_ENABLED",
        StatusCodes.Status403Forbidden,
        "Client diagnostics are not enabled for you: the server asked for nothing, so there is nothing to take.");

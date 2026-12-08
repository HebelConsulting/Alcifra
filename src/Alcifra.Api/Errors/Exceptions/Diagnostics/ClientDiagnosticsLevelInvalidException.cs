using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Diagnostics;

/// <summary>A policy update named a level outside the defined set (#2684, ADR 1146).</summary>
public sealed class ClientDiagnosticsLevelInvalidException(int level)
    : ClientDiagnosticsException(
        "CLIENT_DIAGNOSTICS_LEVEL_INVALID",
        StatusCodes.Status400BadRequest,
        $"Level {level} is not a diagnostic level: use 0 (off), 1 (debug), 2 (information), 3 (warning) or 4 (error).");

using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>A certificate with this thumbprint is already registered for this tenant (live or revoked history).</summary>
public sealed class SourceExporterAlreadyRegisteredException : SourceExporterException
{
    public SourceExporterAlreadyRegisteredException(string name, bool revoked)
        : base("SOURCE_EXPORTER_ALREADY_REGISTERED", StatusCodes.Status409Conflict,
            revoked
                ? $"A source exporter named '{name}' was already registered with this certificate and later revoked. Register a new certificate instead of reusing a revoked one."
                : $"A source exporter named '{name}' is already registered with this certificate.")
    {
    }
}

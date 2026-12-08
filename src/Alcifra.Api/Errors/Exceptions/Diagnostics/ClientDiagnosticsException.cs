namespace Alcifra.Api.Errors.Exceptions.Diagnostics;

/// <summary>Base for client-diagnostics refusals (#2684, ADR 1146).</summary>
public abstract class ClientDiagnosticsException(string errorCode, int statusCode, string message)
    : ApiException(errorCode, statusCode, message);

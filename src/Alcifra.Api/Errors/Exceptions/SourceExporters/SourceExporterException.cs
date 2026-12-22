namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

// Base class for source-exporter identity errors (ADR 1231, slice 1): registering, reading and revoking trusted
// source-exporter identities. Concrete errors inherit from this so a caller can catch the whole area.
public abstract class SourceExporterException : ApiException
{
    protected SourceExporterException(string errorCode, int statusCode, string message)
        : base(errorCode, statusCode, message)
    {
    }
}

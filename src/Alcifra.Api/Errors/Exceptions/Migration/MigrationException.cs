namespace Alcifra.Api.Errors.Exceptions.Migration;

/// <summary>Base for source-exporter migration refusals (ADR 1231, slice 3).</summary>
public abstract class MigrationException : ApiException
{
    protected MigrationException(string errorCode, int statusCode, string message)
        : base(errorCode, statusCode, message)
    {
    }
}

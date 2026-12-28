namespace Alcifra.Api.Errors.Exceptions.Diagnostics;

/// <summary>Base for the metadata cache diagnostics endpoint's refusals.</summary>
public abstract class MetadataCacheException(string errorCode, int statusCode, string message)
    : ApiException(errorCode, statusCode, message);

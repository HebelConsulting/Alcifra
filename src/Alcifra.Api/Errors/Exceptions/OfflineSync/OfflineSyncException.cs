namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>Base for offline write-back signing refusals (ADR 1230).</summary>
public abstract class OfflineSyncException : ApiException
{
    protected OfflineSyncException(string errorCode, int statusCode, string message)
        : base(errorCode, statusCode, message)
    {
    }
}

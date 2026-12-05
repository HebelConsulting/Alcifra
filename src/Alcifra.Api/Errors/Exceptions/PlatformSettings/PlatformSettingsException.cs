namespace Alcifra.Api.Errors.Exceptions.PlatformSettings;

// Base class for the installation's platform-wide settings (owner decision 2026-12-05, #2615), a platform
// administrator's surface.
public abstract class PlatformSettingsException : ApiException
{
    protected PlatformSettingsException(string errorCode, int statusCode, string message)
        : base(errorCode, statusCode, message)
    {
    }
}

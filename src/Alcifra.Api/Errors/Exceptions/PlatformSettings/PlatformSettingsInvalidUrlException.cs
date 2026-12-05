using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.PlatformSettings;

/// <summary>A setting that names an address was given something that is not an absolute http(s) one: the phone must be able
/// to reach it, and the app checks a distributor's endpoint against it — anything else would be refused on every phone.</summary>
public sealed class PlatformSettingsInvalidUrlException : PlatformSettingsException
{
    public PlatformSettingsInvalidUrlException(string key)
        : base("PLATFORM_SETTINGS_INVALID_URL", StatusCodes.Status400BadRequest,
            $"The setting '{key}' needs an absolute http or https address.")
    {
    }
}

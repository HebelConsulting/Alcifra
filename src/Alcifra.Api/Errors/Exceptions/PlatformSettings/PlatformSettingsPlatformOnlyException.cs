using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.PlatformSettings;

/// <summary>Somebody other than a platform administrator asked for the installation's platform-wide settings.</summary>
public sealed class PlatformSettingsPlatformOnlyException : PlatformSettingsException
{
    public PlatformSettingsPlatformOnlyException()
        : base("PLATFORM_SETTINGS_PLATFORM_ONLY", StatusCodes.Status403Forbidden,
            "Only a platform administrator maintains the installation's settings.")
    {
    }
}

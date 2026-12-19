using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Principals;

/// <summary>
/// A preferred-language preference named a language this installation does not support (#2472).
/// </summary>
/// <remarks>
/// Refused rather than stored, like an unknown display zone (#1254): an unsupported code would silently fall
/// back to the installation default, so the user could not tell that what they chose was ignored. Clearing the
/// preference is always available and returns to the configured default.
/// </remarks>
public sealed class UnknownLanguageException : PrincipalException
{
    public UnknownLanguageException(string language)
        : base("UNKNOWN_LANGUAGE", StatusCodes.Status400BadRequest,
            $"'{language}' is not a language this server supports. Use one of en, de, it or es, or clear the setting "
            + "to follow the installation default.")
    {
    }
}

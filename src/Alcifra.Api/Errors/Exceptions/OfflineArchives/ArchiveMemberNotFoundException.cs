using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineArchives;

/// <summary>An archive asked to include a member this tenant does not have — by the name given.</summary>
public sealed class ArchiveMemberNotFoundException(string email) : OfflineArchiveException(
    "ARCHIVE_MEMBER_NOT_FOUND", StatusCodes.Status400BadRequest,
    $"'{email}' is not a member of this organisation, so the archive cannot be sealed to them.")
{
}

using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Documents;

/// <summary>The caller does not hold the right a shared document operation requires (ADR 1230 slice 3).</summary>
public sealed class DocumentAccessDeniedException(string action)
    : DocumentException("DOCUMENT_ACCESS_DENIED", StatusCodes.Status403Forbidden,
        $"You do not have permission to {action} this document.")
{
}

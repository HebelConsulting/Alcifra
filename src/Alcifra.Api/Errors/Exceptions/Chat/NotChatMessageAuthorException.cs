using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Chat;

// Thrown when someone other than the message's author tries to edit it (#2952; author-only, ADR 1251).
public sealed class NotChatMessageAuthorException : ChatException
{
    public NotChatMessageAuthorException()
        : base("NOT_CHAT_MESSAGE_AUTHOR", StatusCodes.Status403Forbidden, "Only the author of a chat message can edit it.")
    {
    }
}

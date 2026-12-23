using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Chat;

// Thrown when an edit or history read names a chat message that is not on this document.
public sealed class ChatMessageNotFoundException : ChatException
{
    public ChatMessageNotFoundException()
        : base("CHAT_MESSAGE_NOT_FOUND", StatusCodes.Status404NotFound, "The chat message was not found on this document.")
    {
    }
}

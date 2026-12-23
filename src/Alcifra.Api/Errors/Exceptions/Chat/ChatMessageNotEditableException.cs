using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Chat;

// Thrown when an edit names a system thread entry (a version event or attachment refusal); only UserPosts are editable.
public sealed class ChatMessageNotEditableException : ChatException
{
    public ChatMessageNotEditableException()
        : base("CHAT_MESSAGE_NOT_EDITABLE", StatusCodes.Status400BadRequest, "Only a posted comment or reply can be edited.")
    {
    }
}

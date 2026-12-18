namespace Alcifra.Domain.Notifications;

/// <summary>
/// A core-generated notification's text as closed-list tokens plus structured arguments (#2472): the stored form
/// every reader resolves in their own language, while the English snapshot lives beside it in the notification's
/// Title and Body for older clients and e-mail.
/// </summary>
/// <param name="TitleToken">One of the closed tokens of the shared <c>SystemText</c> closed list.</param>
/// <param name="BodyToken">One of the closed tokens of the shared <c>SystemText</c> closed list.</param>
/// <param name="Arguments">The named values the tokens' sentences use; null where the tokens take none.</param>
public sealed record SystemNotificationText(string TitleToken, string BodyToken, IReadOnlyDictionary<string, string>? Arguments = null)
{
    /// <summary>Builds a text from its tokens and named values, in the order the sentences use them.</summary>
    public static SystemNotificationText Of(string titleToken, string bodyToken, params (string Name, string? Value)[] arguments) =>
        new(titleToken, bodyToken, arguments.Length == 0 ? null : arguments.ToDictionary(a => a.Name, a => a.Value ?? string.Empty, StringComparer.Ordinal));
}

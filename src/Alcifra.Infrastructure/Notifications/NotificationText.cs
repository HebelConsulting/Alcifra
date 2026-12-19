using System.Globalization;
using System.Text.Json;
using Alcifra.Domain.Notifications;
using Alcifra.Localization;
using Alcifra.Presentation;
using Microsoft.Extensions.Configuration;

namespace Alcifra.Infrastructure.Notifications;

/// <summary>
/// Stores and reads a notification's system text (#2472): the closed tokens and their JSON arguments are written
/// beside the English fallback snapshot, and a plain (module-provided) notification leaves them untouched.
/// </summary>
public static class NotificationText
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The English sentence for a closed token, stored as the fallback snapshot for old clients and old rows.</summary>
    public static string ResolveEnglish(string token, IReadOnlyDictionary<string, string>? arguments) =>
        SystemText.Resolve(token, arguments, key => Strings.Get(key, CultureInfo.InvariantCulture)) ?? token;

    /// <summary>
    /// The language to render a recipient's system e-mail in (#2472): their own choice when it is a supported
    /// language, else <c>Localization:DefaultLanguage</c>, else English.
    /// </summary>
    public static string LanguageFor(string? preferredLanguage, IConfiguration? configuration) =>
        Languages.KnownCode(preferredLanguage)
        ?? Languages.KnownCode(configuration?["Localization:DefaultLanguage"])
        ?? Languages.DefaultCode;

    /// <summary>
    /// Resolves a stored system token in <paramref name="language"/> for an outbound e-mail, falling back to the
    /// stored text when the token or one of its arguments is unavailable (plain/module text is never resolved).
    /// </summary>
    public static string ResolveForLanguage(
        string fallback, string? token, string? argumentsJson, string language) =>
        SystemText.ResolveOrFallback(fallback, token, ArgumentsOf(argumentsJson),
            key => Strings.Get(key, CultureInfo.GetCultureInfo(language)));

    /// <summary>Fills a new notification's tokens, arguments and English fallback from <paramref name="text"/>.</summary>
    public static void Fill(Notification notification, SystemNotificationText text)
    {
        var arguments = text.Arguments is { Count: > 0 } values ? values : null;
        notification.Title = ResolveEnglish(text.TitleToken, arguments);
        notification.Body = ResolveEnglish(text.BodyToken, arguments);
        notification.SystemTitleToken = text.TitleToken;
        notification.SystemBodyToken = text.BodyToken;
        notification.SystemArguments = arguments is null ? null : JsonSerializer.Serialize(arguments, Json);
    }

    /// <summary>The stored arguments of a notification row, or null when none / unreadable.</summary>
    public static IReadOnlyDictionary<string, string>? ArgumentsOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The wire map of a row's stored arguments, or null when none / unreadable.</summary>
    public static Dictionary<string, string>? WireArguments(string? json) =>
        ArgumentsOf(json) is { } arguments ? new Dictionary<string, string>(arguments, StringComparer.Ordinal) : null;
}

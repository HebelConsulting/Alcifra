using System.Collections;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Configuration;
using System.Xml.Serialization;
using Alcifra.Api.Controllers;
using Alcifra.ApiClient;
using Alcifra.Domain.Notifications;
using Alcifra.Infrastructure.Notifications;
using Alcifra.Localization;
using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// #2472: system-written notification text is stored as a closed token pair plus structured arguments, so every
// reader resolves the sentence in their own language while the stored English title/body stays as fallback for
// older clients and e-mail.
public sealed class NotificationSystemTextTests
{
    private static readonly CultureInfo[] Cultures =
    [
        CultureInfo.InvariantCulture,
        new("de"),
        new("it"),
        new("es"),
    ];

    // Every named argument the closed list defines at this version; supplying all of them lets a token resolve.
    private static readonly string[] ArgumentNames =
    [
        "documentName", "reason", "authorName", "spaceName", "expiresOn", "percent", "quota", "used", "note",
        "setByName", "moduleId", "endsOn", "endedOn", "graceUntil", "graceEndedOn", "folderName", "failures",
        "since", "lastError", "resourceName", "window", "bookingName", "added", "removed", "keyLabel", "revokedBy",
    ];

    private static IReadOnlyDictionary<string, string> SampleArguments() =>
        ArgumentNames.ToDictionary(name => name, _ => "X", StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, (string Key, string[] ArgumentNames)> ClosedTokens()
    {
        var table = (IDictionary)typeof(SystemText)
            .GetField("Tokens", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        var result = new Dictionary<string, (string, string[])>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in table)
        {
            var token = entry.Value!;
            var key = (string)token.GetType().GetProperty("LocalizationKey")!.GetValue(token)!;
            var arguments = ((IEnumerable)token.GetType().GetProperty("Arguments")!.GetValue(token)!)
                .Cast<(string Name, SystemText.ArgumentKind Kind)>()
                .Select(a => a.Name)
                .ToArray();
            result[(string)entry.Key] = (key, arguments);
        }

        return result;
    }

    [Fact]
    public void Every_closed_token_resolves_in_every_language_with_all_its_arguments()
    {
        var tokens = ClosedTokens();
        var arguments = SampleArguments();
        arguments = new Dictionary<string, string>(arguments, StringComparer.Ordinal) { ["reason"] = "lost" };

        foreach (var culture in Cultures)
        {
            foreach (var (token, (key, _)) in tokens)
            {
                var resolved = SystemText.Resolve(token, arguments, k => Strings.Get(k, culture));

                Assert.False(string.IsNullOrWhiteSpace(resolved), $"{token} in {culture.Name}");
                Assert.DoesNotContain("{", resolved!, StringComparison.Ordinal);
                // A missing translation would return the key itself; a translated sentence never equals the key.
                Assert.NotEqual(key, resolved);
            }
        }
    }

    [Fact]
    public void The_outbound_email_language_is_the_users_choice_then_the_configured_default_then_english()
    {
        static IConfiguration Configured(string? code) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Localization:DefaultLanguage"] = code })
            .Build();

        Assert.Equal("de", NotificationText.LanguageFor("DE", null));
        Assert.Equal("it", NotificationText.LanguageFor(null, Configured("it")));
        Assert.Equal("it", NotificationText.LanguageFor("fr", Configured("it")));
        Assert.Equal("en", NotificationText.LanguageFor(null, new ConfigurationBuilder().Build()));
        Assert.Equal("en", NotificationText.LanguageFor("fr", Configured("xx")));
    }

    [Fact]
    public void Resolving_for_language_uses_that_language_and_falls_back_to_the_stored_text()
    {
        var arguments = "{\"documentName\":\"Vertrag\"}";
        var german = CultureInfo.GetCultureInfo("de");

        var resolved = NotificationText.ResolveForLanguage(
            "Fallback body", SystemText.ReviewRequestedBody, arguments, "de");

        Assert.Equal(
            string.Format(german, Strings.Get("NotifReviewRequestedBody", german), "Vertrag"),
            resolved);
        Assert.Equal("Fallback body",
            NotificationText.ResolveForLanguage("Fallback body", "{notification.not-listed}", arguments, "de"));
        Assert.Equal("Fallback body",
            NotificationText.ResolveForLanguage("Fallback body", SystemText.ReviewRequestedBody, null, "de"));
    }

    [Fact]
    public void Every_outbound_email_sentence_is_translated_in_all_four_languages()
    {
        foreach (var key in new[] { "NotifEmailGenericSubject", "SmtpTestSubject", "SmtpTestBody" })
        {
            var english = Strings.Get(key, CultureInfo.InvariantCulture);
            Assert.NotEqual(key, english);
            foreach (var culture in Cultures.Skip(1))
            {
                var translated = Strings.Get(key, culture);
                Assert.NotEqual(key, translated);
                Assert.NotEqual(english, translated);
            }
        }
    }

    [Fact]
    public void A_closed_token_has_a_sentence_in_english_and_german()
    {
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["documentName"] = "Vertrag" };
        var english = SystemText.Resolve(SystemText.ReviewRequestedBody, arguments, k => Strings.Get(k, CultureInfo.InvariantCulture));
        var german = SystemText.Resolve(SystemText.ReviewRequestedBody, arguments, k => Strings.Get(k, new CultureInfo("de")));

        Assert.Equal("You've been asked to review 'Vertrag'.", english);
        Assert.NotEqual(english, german);
        Assert.Contains("Vertrag", german, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_token_or_missing_argument_falls_back_to_the_stored_text()
    {
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["documentName"] = "Doc" };

        Assert.Null(SystemText.Resolve("{notification.not-listed}", arguments, k => k));
        Assert.Null(SystemText.Resolve(SystemText.ReviewRequestedBody, null, k => k));
        Assert.Null(SystemText.Resolve(SystemText.ReviewRequestedBody, new Dictionary<string, string>(StringComparer.Ordinal), k => k));
        Assert.Equal("Stored title", SystemText.ResolveOrFallback("Stored title", "{notification.not-listed}", arguments, k => k));
        Assert.Equal("Stored body", SystemText.ResolveOrFallback("Stored body", SystemText.ReviewRequestedBody, null, k => k));
    }

    [Fact]
    public void A_revocation_reason_code_is_translated_and_a_persons_words_stay_as_written()
    {
        static string Resolve(string reason) => SystemText.Resolve(
            SystemText.CertificateRevokedBody,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["revokedBy"] = "Ada", ["reason"] = reason },
            k => Strings.Get(k, new CultureInfo("de")))!;

        var code = Resolve("lost");
        var words = Resolve("Card swapped at the front desk");

        Assert.Contains(Strings.Get("RevokeReasonLost", new CultureInfo("de")), code, StringComparison.Ordinal);
        Assert.Contains("Card swapped at the front desk", words, StringComparison.Ordinal);
        Assert.DoesNotContain("RevokeReason", words, StringComparison.Ordinal);
    }

    [Fact]
    public void Filling_a_notification_stores_tokens_arguments_and_the_english_fallback()
    {
        var notification = NewNotification();
        var text = SystemNotificationText.Of(SystemText.ReviewRequestedTitle, SystemText.ReviewRequestedBody,
            ("documentName", "Vertrag"));

        NotificationText.Fill(notification, text);

        Assert.Equal("Review requested", notification.Title);
        Assert.Equal("You've been asked to review 'Vertrag'.", notification.Body);
        Assert.Equal(SystemText.ReviewRequestedTitle, notification.SystemTitleToken);
        Assert.Equal(SystemText.ReviewRequestedBody, notification.SystemBodyToken);
        Assert.Equal("Vertrag", NotificationText.ArgumentsOf(notification.SystemArguments)!["documentName"]);
        Assert.Equal("Vertrag", NotificationText.WireArguments(notification.SystemArguments)!["documentName"]);
        Assert.Null(NotificationText.ArgumentsOf(null));
        Assert.Null(NotificationText.WireArguments("not json"));
    }

    [Fact]
    public void The_notification_resource_carries_its_arguments_in_json_and_xml()
    {
        var resource = new NotificationsController.NotificationResource
        {
            Id = Guid.NewGuid(),
            Type = nameof(NotificationType.ReviewAssigned),
            Title = "Review requested",
            Body = "You've been asked to review 'Vertrag'.",
            SystemTitleToken = SystemText.ReviewRequestedTitle,
            SystemBodyToken = SystemText.ReviewRequestedBody,
            SystemArguments = [new() { Name = "documentName", Value = "Vertrag" }],
        };

        var serializer = new XmlSerializer(typeof(NotificationsController.NotificationResource));
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        serializer.Serialize(writer, resource);
        var xml = writer.ToString();

        Assert.Contains("SystemBodyToken", xml, StringComparison.Ordinal);
        Assert.Contains("Vertrag", xml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_shared_client_reads_tokens_and_resolves_them_in_the_readers_language()
    {
        var handler = new Answers(request => request.RequestUri!.AbsolutePath switch
        {
            "/api" => """{"links":[{"rel":"notifications","href":"/api/notifications","method":"GET"}]}""",
            "/api/notifications" => """
                {
                  "notifications": [{
                    "id": "11111111-1111-1111-1111-111111111111",
                    "type": "ReviewAssigned",
                    "title": "Review requested",
                    "body": "You've been asked to review 'Vertrag'.",
                    "systemTitleToken": "{notification.review-requested}",
                    "systemBodyToken": "{notification.review-requested.body}",
                    "systemArguments": [{ "name": "documentName", "value": "Vertrag" }],
                    "eventCount": 1,
                    "createdAt": "2026-12-17T10:00:00Z",
                    "isRead": false,
                    "links": []
                  }],
                  "unreadCount": 1,
                  "links": []
                }
                """,
            _ => throw new InvalidOperationException($"Unexpected request {request.RequestUri}"),
        });
        var core = ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") });

        var list = await new NotificationsClient(core).GetNotificationsAsync();
        var row = Assert.Single(list.Items);
        var german = new CultureInfo("de");

        Assert.Equal(SystemText.ReviewRequestedTitle, row.SystemTitleToken);
        Assert.Equal(SystemText.ReviewRequestedBody, row.SystemBodyToken);
        Assert.Equal("Vertrag", row.SystemArguments!["documentName"]);
        Assert.Equal(Strings.Get("NotifReviewRequested", german), row.ResolvedTitle(k => Strings.Get(k, german)));
        Assert.Equal(
            string.Format(german, Strings.Get("NotifReviewRequestedBody", german), "Vertrag"),
            row.ResolvedBody(k => Strings.Get(k, german)));
    }

    private static Notification NewNotification() => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        RecipientUserId = Guid.NewGuid(),
        Type = NotificationType.ReviewAssigned,
        Title = string.Empty,
        Body = string.Empty,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class Answers(Func<HttpRequestMessage, string> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer(request), Encoding.UTF8, "application/json"),
            });
    }
}

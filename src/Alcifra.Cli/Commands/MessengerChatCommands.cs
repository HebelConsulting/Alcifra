using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.Cli.Infrastructure;
using Alcifra.Keys.Envelopes;
using Alcifra.Messenger.Client;
using Alcifra.Messenger.Client.Api;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>Opening a conversation or sending a message the way a client does: sealed with the caller's software key.</summary>
public sealed class MessengerDirectSettings : MessengerSettings
{
    [CommandArgument(0, "<email>")]
    [Description("The address of the person to open the one-to-one chat with (must have an enrolled key).")]
    public string Email { get; init; } = string.Empty;

    public override ValidationResult Validate() => this switch
    {
        _ when base.Validate() is { Successful: false } failed => failed,
        _ when string.IsNullOrWhiteSpace(Email) => ValidationResult.Error("Name the person's e-mail address."),
        _ => ValidationResult.Success(),
    };
}

public sealed class MessengerGroupSettings : MessengerSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The group's name (an existing group with this name is returned).")]
    public string Name { get; init; } = string.Empty;

    [CommandOption("--member <EMAIL>")]
    [Description("A person to include (repeat for each; everyone must have an enrolled key).")]
    public string[] Members { get; init; } = [];

    public override ValidationResult Validate() => this switch
    {
        _ when base.Validate() is { Successful: false } failed => failed,
        _ when string.IsNullOrWhiteSpace(Name) => ValidationResult.Error("Name the group."),
        _ when Members.Length == 0 || Members.Any(string.IsNullOrWhiteSpace) => ValidationResult.Error("Name at least one --member <EMAIL>."),
        _ => ValidationResult.Success(),
    };
}

public sealed class MessengerSendSettings : MessengerSettings
{
    [CommandOption("--key-file <FILE>")]
    [Description("The software composite key (from `alcifra certificates kem-keygen --holder ...`) that opens the caller's copy of the conversation key.")]
    public string? KeyFile { get; init; }

    [CommandArgument(0, "<conversation-id>")]
    [Description("The conversation to send to (the id `messenger direct` or `messenger group` printed).")]
    public string ConversationId { get; init; } = string.Empty;

    [CommandOption("--text <TEXT>")]
    [Description("The message text. It is sealed to the conversation's key before it leaves this machine.")]
    public string Text { get; init; } = string.Empty;

    public override ValidationResult Validate() => this switch
    {
        _ when base.Validate() is { Successful: false } failed => failed,
        _ when !Guid.TryParse(ConversationId, out _) => ValidationResult.Error("Name the conversation by its id."),
        _ when Text.Length == 0 => ValidationResult.Error("Name the message with --text <TEXT>."),
        _ when string.IsNullOrWhiteSpace(KeyFile) => ValidationResult.Error("Sending needs --key-file <FILE>: the caller's software key opens the conversation key."),
        _ when !File.Exists(KeyFile!) => ValidationResult.Error($"No such key file: {KeyFile}"),
        _ => ValidationResult.Success(),
    };
}

/// <summary>Opens the caller's one-to-one chat with a person, creating it on first use. Prints the conversation id.</summary>
public sealed class MessengerDirectCommand(ILogger<MessengerDirectCommand> logger) : AsyncCommand<MessengerDirectSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, MessengerDirectSettings settings, CancellationToken cancellationToken)
    {
        var (http, storage, api, _, session) = await MessengerChat.OpenAsync(settings, keyFile: null, logger, cancellationToken);
        using (http)
        using (storage)
        {
            var list = await api.ConversationsAsync(cancellationToken);
            var person = await MessengerChat.PersonAsync(api, settings.Email, cancellationToken);
            var conversation = await MessengerSession.RunAsync(() => session.StartDirectAsync(list, person, cancellationToken));
            // DATA output (ADR 0906): the id a script captures as `id=$(alcifra messenger direct …)`.
            Console.Out.WriteLine(conversation.Id.ToString());
            logger.LogInformation("Direct chat with {Email} is {ConversationId}", person.Email, conversation.Id);
            return 0;
        }
    }
}

/// <summary>Opens a named group (an existing one with the name is returned) with the named members. Prints its id.</summary>
public sealed class MessengerGroupCommand(ILogger<MessengerGroupCommand> logger) : AsyncCommand<MessengerGroupSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, MessengerGroupSettings settings, CancellationToken cancellationToken)
    {
        var (http, storage, api, me, session) = await MessengerChat.OpenAsync(settings, keyFile: null, logger, cancellationToken);
        using (http)
        using (storage)
        {
            var list = await api.ConversationsAsync(cancellationToken);
            var existing = list.Items.FirstOrDefault(c => !c.IsDirect && !c.Restored && string.Equals(c.Name, settings.Name, StringComparison.Ordinal));
            if (existing is not null)
            {
                Console.Out.WriteLine(existing.Id.ToString());
                logger.LogInformation("Group {Name} already exists as {ConversationId}", settings.Name, existing.Id);
                return 0;
            }

            var members = new List<Person>();
            foreach (var email in settings.Members.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var person = await MessengerChat.PersonAsync(api, email, cancellationToken);
                if (person.Id != me.UserId)
                {
                    members.Add(person);
                }
            }

            var conversation = await MessengerSession.RunAsync(() => session.CreateGroupAsync(list, settings.Name, members, cancellationToken));
            // DATA output (ADR 0906): the id a script captures.
            Console.Out.WriteLine(conversation.Id.ToString());
            logger.LogInformation("Created group {Name} ({ConversationId}) with {Members} member(s)", settings.Name, conversation.Id, members.Count);
            return 0;
        }
    }
}

/// <summary>Sends one text message to a conversation, sealed with the caller's software composite key.</summary>
public sealed class MessengerSendCommand(ILogger<MessengerSendCommand> logger) : AsyncCommand<MessengerSendSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, MessengerSendSettings settings, CancellationToken cancellationToken)
    {
        var (http, storage, api, _, session) = await MessengerChat.OpenAsync(settings, settings.KeyFile, logger, cancellationToken);
        using (http)
        using (storage)
        {
            var id = Guid.Parse(settings.ConversationId);
            var list = await api.ConversationsAsync(cancellationToken);
            var conversation = list.Items.SingleOrDefault(c => c.Id == id)
                ?? throw new CliException($"No conversation {id} for this user.");
            var (first, _) = await session.MessagesAsync(conversation, cancellationToken);
            var message = await MessengerSession.RunAsync(() => session.SendAsync(conversation, first, settings.Text, cancellationToken: cancellationToken));
            logger.LogInformation("Sent message {MessageId} in conversation {ConversationId}", message.Id, conversation.Id);
            return 0;
        }
    }
}

internal static class MessengerChat
{
    internal sealed record Me(Guid UserId, string Email);

    internal static async Task<(HttpClient Http, HttpClient Storage, MessengerApi Api, Me Me, ChatSession Session)> OpenAsync(
        MessengerSettings settings, string? keyFile, ILogger logger, CancellationToken cancellationToken)
    {
        var (http, storage, api) = await MessengerSession.OpenAsync(settings, logger, cancellationToken);
        try
        {
            var me = await MeAsync(http, cancellationToken);
            IConversationKeyOpener opener = keyFile is { Length: > 0 } path
                ? new CompositeKeyFileOpener(path)
                : NoKeyFileOpener.Instance;
            var session = new ChatSession(api, opener, me.UserId, me.Email);
            return (http, storage, api, me, session);
        }
        catch
        {
            http.Dispose();
            storage.Dispose();
            throw;
        }
    }

    internal static async Task<Person> PersonAsync(MessengerApi api, string email, CancellationToken cancellationToken)
    {
        var people = await api.PeopleAsync(email, cancellationToken);
        return people.Items.FirstOrDefault(p => string.Equals(p.Email, email, StringComparison.OrdinalIgnoreCase))
            ?? throw new CliException($"No user with an enrolled key has the address {email}.");
    }

    private static async Task<Me> MeAsync(HttpClient http, CancellationToken cancellationToken)
    {
        var api = new AlcifraApi(http);
        var me = await api.GetAsync(await new Hypermedia(api).RootHrefAsync("me", cancellationToken), cancellationToken);
        var userId = me.TryGetProperty("userId", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var parsed)
            ? parsed
            : throw new CliException("The session names no user.");
        var email = me.TryGetProperty("email", out var address) ? address.GetString() : null;
        return email is { Length: > 0 }
            ? new Me(userId, email)
            : throw new CliException("The session names no user e-mail address.");
    }

    private sealed class NoKeyFileOpener : IConversationKeyOpener
    {
        public static readonly NoKeyFileOpener Instance = new();

        public Task<byte[]> OpenAsync(byte[] wrappedKey, CancellationToken cancellationToken = default) =>
            throw new CliException("Opening the caller's conversation key needs --key-file <FILE>.");
    }

    // The key file is a software composite key (kem-keygen): its two halves open the CMS envelope the conversation
    // key arrives in, as the desktop's composite opener does (ADR 1228's sibling path, #1860).
    private sealed class CompositeKeyFileOpener(string path) : IConversationKeyOpener
    {
        public Task<byte[]> OpenAsync(byte[] wrappedKey, CancellationToken cancellationToken = default)
        {
            try
            {
                using var key = SoftwareCompositeKey.Load(path);
                return Task.FromResult(EnvelopeOpener.Open(wrappedKey, key).Content);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                or EnvelopeException or CryptographicException or ArgumentException)
            {
                throw new CliException($"The key file {path} does not open the conversation key: {e.Message}");
            }
        }
    }
}

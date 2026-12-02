using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.Pass.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

/// <summary>
/// Which installation the shared session (ADR 1071) points at, as whom, and which of the person's hardware keys the
/// installation knows, and which stores it may read: the questions behind most "could not be read" and empty answers.
/// </summary>
public sealed class WhoAmICommand(ILogger<WhoAmICommand> logger) : AsyncCommand<SessionSettings>
{
    /// <summary>What the session is, read once: who, the person's enrolled keys, and which build the installation runs.</summary>
    /// <param name="Stores">The stores the person may read, each as <c>--store</c> accepts it.</param>
    /// <param name="ServerVersion">The server's own build version (ADR 0512), or null where the root does not say.</param>
    internal sealed record Identity(string Installation, WhoAmIInfo Me, IReadOnlyList<EnrolledCertificatesClient.Enrolled> Keys, IReadOnlyList<string> Stores, string? ServerVersion);

    protected override async Task<int> ExecuteAsync(CommandContext context, SessionSettings settings, CancellationToken cancellationToken)
    {
        using var session = Session.FromEnvironment(url: settings.Url);
        logger.LogInformation("{Identity}", Describe(await ReadAsync(session, cancellationToken)));
        return 0;
    }

    internal static async Task<Identity> ReadAsync(Session session, CancellationToken cancellationToken)
    {
        var (stores, offersMyPasswords) = await session.Passwords.ListStoresAsync(cancellationToken);
        return new(session.Url,
            await new WhoAmIClient(session.Core).GetAsync(cancellationToken),
            await new EnrolledCertificatesClient(session.Core).GetMineAsync(cancellationToken),
            StoreCatalog.CompletionNames(stores, offersMyPasswords),
            // Rides the root read the other calls already cost (ApiCore caches it, ADR 0557).
            await session.Core.GetServerVersionAsync(cancellationToken));
    }

    /// <summary>The lines a person reads, aligned as the login prints its own.</summary>
    internal static string Describe(Identity identity)
    {
        var usable = identity.Keys.Count(k => k.Usable && k.RevokedAt is null);
        var keys = identity.Keys.Count == 0
            ? "none enrolled: a store's entries cannot be opened"
            : $"{identity.Keys.Count} enrolled, {usable} usable ({string.Join(", ", identity.Keys.Select(k => k.Label))})";
        return string.Join('\n',
            $"Installation    {identity.Installation}",
            // Which build the installation runs, beside `apass --version`'s own (issue #2556).
            $"Server version  {identity.ServerVersion ?? "not advertised"}",
            $"Signed in as    {identity.Me.UserName ?? "(unknown)"}",
            $"Tenant          {identity.Me.TenantName ?? "(none)"}",
            $"Hardware keys   {keys}",
            $"Stores          {string.Join(", ", identity.Stores)}");
    }
}

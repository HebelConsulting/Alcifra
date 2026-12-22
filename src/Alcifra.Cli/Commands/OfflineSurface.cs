using System.Globalization;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Infrastructure;
using Alcifra.HardwareKeys;
using Alcifra.SealedArchive;
using Alcifra.SealedArchive.Errors;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>Settings shared by the offline commands: an optional installation for the online half; a session is required only where the command talks to the server (ADR 1246).</summary>
public class OfflineSettings : ApiSettings
{
    /// <summary>The access token from the environment, never an option.</summary>
    public string ResolvedToken => Variable(TokenVariable);

    /// <summary>Whether a session for an installation is present in the environment.</summary>
    public bool HasSession => !string.IsNullOrWhiteSpace(ResolvedUrl) && !string.IsNullOrEmpty(ResolvedToken);

    public override ValidationResult Validate() => ValidationResult.Success();

    /// <summary>Whether two API roots name the same installation.</summary>
    public static bool SameApiRoot(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
        && string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The online core when the session belongs to <paramref name="apiRoot"/>, else null (used for best-effort refreshes).</summary>
    public ApiCore? TryOnlineCore(string apiRoot) =>
        HasSession && SameApiRoot(ResolvedUrl, apiRoot) ? OfflineCliHost.Core(apiRoot, ResolvedToken) : null;

    /// <summary>
    /// The online core for the copy's installation, or a refusal naming the sign-in to run. Never sends a session's
    /// token to a different installation than the one it was issued for.
    /// </summary>
    public ApiCore RequireOnlineCore(string apiRoot)
    {
        if (!HasSession || !SameApiRoot(ResolvedUrl, apiRoot))
        {
            throw new CliException(
                $"This offline copy belongs to {apiRoot}. Sign in to that installation first: alcifra login --url {apiRoot}");
        }

        return OfflineCliHost.Core(apiRoot, ResolvedToken);
    }
}

/// <summary>The offline copy a command is working on: its working store and, for a lazy cache, the key handle to dispose.</summary>
public sealed class OfflineWorkspace(OfflineWorkspaceState state, OfflineWorkingStore store, OfflineLazyCache? cache = null) : IDisposable
{
    public OfflineWorkspaceState State { get; } = state;

    public OfflineWorkingStore Store { get; } = store;

    public void Dispose() => cache?.Dispose();
}

/// <summary>
/// Shared plumbing of the <c>alcifra offline</c> branch (ADR 1246): turning an expected domain refusal into one readable
/// <see cref="CliException"/> (exit 4) instead of an "unexpected" bug, opening the current workspace's sealed store,
/// and the few formatting/parse helpers every command shares.
/// </summary>
public static class OfflineSurface
{
    /// <summary>Base of the offline commands: expected domain failures become a readable <see cref="CliException"/>.</summary>
    public abstract class Command<TSettings>(ILogger logger) : AsyncCommand<TSettings>
        where TSettings : CommandSettings
    {
        protected ILogger Logger { get; } = logger;

        protected sealed override async Task<int> ExecuteAsync(CommandContext context, TSettings settings, CancellationToken cancellationToken)
        {
            try
            {
                return await RunAsync(context, settings, cancellationToken);
            }
            catch (CliException)
            {
                throw;
            }
            catch (Exception e) when (IsExpectedFailure(e))
            {
                throw new CliException(e.Message);
            }
        }

        protected abstract Task<int> RunAsync(CommandContext context, TSettings settings, CancellationToken cancellationToken);
    }

    /// <summary>Whether an exception is a named refusal a person can act on (so the command fails with exit 4 and the sentence).</summary>
    public static bool IsExpectedFailure(Exception exception) => exception is
        OfflineEditException or OfflineSyncResolutionException or OfflineSyncClientException or OfflineMergeToolException
        or OfflineSigningException or SyncException or OfflineArchiveException or ArchiveWorkingStoreException
        or OfflineLazyCacheException or OfflineWorkingStoreException or SealedArchiveException
        or EnvelopeStaysSealedException or EnvelopeNotOpenedException or KeyPromptCancelledException
        or CardPinRejectedException or ApiActionException;

    /// <summary>Opens the workspace <c>offline open</c> last selected, with its sealed key.</summary>
    public static Task<OfflineWorkspace> OpenWorkspaceAsync(CancellationToken cancellationToken = default) =>
        OpenWorkspaceAsync(OfflineWorkspaceState.Load(), cancellationToken);

    /// <summary>Opens the sealed store a workspace state names.</summary>
    public static async Task<OfflineWorkspace> OpenWorkspaceAsync(OfflineWorkspaceState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.Equals(state.Kind, OfflineWorkspaceState.ArchiveKind, StringComparison.Ordinal))
        {
            var store = await ArchiveWorkingStores.TryOpenAsync(state.Directory, cancellationToken)
                ?? throw new CliException(
                    $"The working store for '{state.Name}' is missing at {state.Directory}. Open the archive again: alcifra offline open <archive.alcifra>");
            return new OfflineWorkspace(state, store);
        }

        if (string.Equals(state.Kind, OfflineWorkspaceState.LazyCacheKind, StringComparison.Ordinal))
        {
            var cache = await OfflineLazyCache.TryOpenDirectoryAsync(state.Directory, OpenKeyEnvelopeAsync, cancellationToken)
                ?? throw new CliException(
                    $"The offline cache for '{state.Name}' is missing at {state.Directory}. Open it again: alcifra offline open --cache <name>");
            return new OfflineWorkspace(state, cache.Store, cache);
        }

        throw new CliException($"The offline workspace file names an unknown kind '{state.Kind}'. Run alcifra offline open again.");
    }

    /// <summary>The shared raw, self-addressed envelope opener for a key file (card hooks installed by the host).</summary>
    public static Task<byte[]> OpenKeyEnvelopeAsync(byte[] envelope, CancellationToken cancellationToken) =>
        EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, cancellationToken);

    /// <summary>An edit session over the workspace's store, carrying the stored author when the copy has one.</summary>
    public static Task<OfflineEditSession> OpenEditorAsync(OfflineWorkspace workspace, CancellationToken cancellationToken = default) =>
        OfflineEditSession.OpenAsync(workspace.Store, AuthorOf(workspace.State), cancellationToken);

    /// <summary>A sync session over the workspace's store, carrying the stored author when the copy has one.</summary>
    public static OfflineSyncSession OpenSyncSession(OfflineWorkspace workspace) =>
        OfflineSyncSession.Open(workspace.Store, AuthorOf(workspace.State));

    /// <summary>The author to stamp on locally created rows, or null when the copy opened without one.</summary>
    public static OfflineSnapshotAuthor? AuthorOf(OfflineWorkspaceState state) =>
        state.UserId is { } userId && !string.IsNullOrWhiteSpace(state.UserDisplayName)
            ? new OfflineSnapshotAuthor(userId, state.UserDisplayName)
            : null;

    /// <summary>
    /// Finds one pending journal entry by its idempotency key or its sequence number (the two columns
    /// <c>offline changes</c> shows first).
    /// </summary>
    public static async Task<SyncJournalEntry> FindEntryAsync(
        OfflineWorkingStore store, string selection, CancellationToken cancellationToken = default)
    {
        var journal = await store.ReadJournalAsync(cancellationToken);
        var text = selection.Trim();
        SyncJournalEntry? entry = null;
        if (Guid.TryParse(text, out var key))
        {
            entry = journal.FirstOrDefault(e => e.IdempotencyKey == key);
        }
        else if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence))
        {
            entry = journal.FirstOrDefault(e => e.Sequence == sequence);
        }
        else
        {
            throw new CliException($"'{selection}' is not a change id or sequence number. Run alcifra offline changes to see them.");
        }

        return entry ?? throw new CliException($"No pending change '{selection}'. Run alcifra offline changes to see the pending journal.");
    }

    /// <summary>One printable tab-separated cell: tabs and line breaks become spaces so the row stays one line.</summary>
    public static string Cell(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty
        : value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>A short machine-readable conflict/error summary for the change list's last column.</summary>
    public static string StateDetail(OfflineChangeRow row)
    {
        if (row.ErrorCode is { Length: > 0 } code)
        {
            return code;
        }

        if (row.Conflict is not { } conflict)
        {
            return string.Empty;
        }

        return conflict.Kind switch
        {
            "indexField" => $"conflict:{conflict.Kind}:{Cell(string.Join(", ", conflict.Values ?? []))}",
            "annotation" => $"conflict:{conflict.Kind}:{Cell(conflict.Text)}",
            "tag" => $"conflict:{conflict.Kind}:{Cell(conflict.Tag)}",
            "document" => $"conflict:{conflict.Kind}:{Cell(conflict.Name)}",
            "content" => $"conflict:{conflict.Kind}:{conflict.Duplicates?.Count ?? 0}",
            _ => $"conflict:{conflict.Kind}",
        };
    }

    /// <summary>DATA output (ADR 0906): one created object's id alone on stdout, for a script to capture.</summary>
    public static void WriteId(Guid id) => WriteDataLine(id.ToString("D"));

    /// <summary>DATA output (ADR 0906): one line a script captures (a change row, an id); diagnostics go through the logger.</summary>
    public static void WriteDataLine(string line) => Console.Out.WriteLine(line);

    /// <summary>Parses an optional ISO date (<c>yyyy-MM-dd</c>) option.</summary>
    public static DateOnly? ParseDate(string? value, string option) =>
        string.IsNullOrWhiteSpace(value) ? null
        : DateOnly.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new CliException($"{option} needs a date as yyyy-MM-dd, not '{value}'.");

    /// <summary>Parses an optional time (<c>HH:mm</c>, also <c>9:50</c> or <c>0950</c>) option.</summary>
    public static TimeOnly? ParseTime(string? value, string option)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (text.Length == 4 && text.All(char.IsAsciiDigit)
            && TimeOnly.TryParseExact(text, "HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var compact))
        {
            return compact;
        }

        return TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : throw new CliException($"{option} needs a time such as 09:50 or 0950, not '{value}'.");
    }

    /// <summary>Whether a date option is parseable, for Spectre's settings validation.</summary>
    public static bool IsValidDate(string? value) =>
        string.IsNullOrWhiteSpace(value) || DateOnly.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Whether a time option is parseable, for Spectre's settings validation.</summary>
    public static bool IsValidTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var text = value.Trim();
        return (text.Length == 4 && text.All(char.IsAsciiDigit)
                && TimeOnly.TryParseExact(text, "HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            || TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    /// <summary>Reads a local file's bytes for an offline edit, refusing a missing path or a directory by name.</summary>
    public static async Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new CliException(Directory.Exists(path)
                ? $"'{path}' is a directory; name the file itself."
                : $"No such file: {path}");
        }

        try
        {
            return await File.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"The file '{path}' could not be read: {e.Message}");
        }
    }
}

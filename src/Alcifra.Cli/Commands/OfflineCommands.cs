using System.ComponentModel;
using System.Globalization;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Infrastructure;
using Alcifra.HardwareKeys;
using Alcifra.SealedArchive;
using Alcifra.SealedArchive.Errors;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class OfflineOpenSettings : OfflineSettings
{
    [CommandArgument(0, "[PATH]")]
    [Description("An .alcifra road copy, or a lazy cache's directory (holding cache.json, store-key.p7m and store/).")]
    public string? Path { get; init; }

    [CommandOption("--cache <NAME_OR_ANCHOR>")]
    [Description("Open an existing lazy cache kept on this device (or by the desktop), by anchor name or anchor id.")]
    public string? Cache { get; init; }

    [CommandOption("--cache-dir <DIR>")]
    [Description("Open the lazy cache stored in this directory.")]
    public string? CacheDirectory { get; init; }

    [CommandOption("--signing-key <FILE>")]
    [Description("A public archive-signing certificate (PEM or DER) to verify the cover; repeatable. Otherwise the installation's cached signing keys are used.")]
    public string[] SigningKeys { get; init; } = [];

    public override ValidationResult Validate() =>
        new string?[] { Path, Cache, CacheDirectory }.Count(value => !string.IsNullOrWhiteSpace(value)) != 1
            ? ValidationResult.Error("Name one of: an .alcifra PATH, --cache <name> or --cache-dir <directory>.")
            : SigningKeys.FirstOrDefault(path => !File.Exists(path)) is { } missing
                ? ValidationResult.Error($"No such signing-key file: {missing}")
                : !string.IsNullOrWhiteSpace(Path) && !File.Exists(Path) && !Directory.Exists(Path)
                    ? ValidationResult.Error($"No such file or directory: {Path}")
                    : !string.IsNullOrWhiteSpace(CacheDirectory) && !Directory.Exists(CacheDirectory)
                        ? ValidationResult.Error($"No such cache directory: {CacheDirectory}")
                        : ValidationResult.Success();
}

/// <summary>
/// Opens an <c>.alcifra</c> road copy or a lazy cache for offline editing (ADR 1246): verifies an installation archive's
/// cover against trusted signing keys, opens or creates its sealed working store, resumes pending edits, and remembers
/// the workspace for the following <c>alcifra offline</c> commands. A source-exporter-signed road copy is refused as
/// read-only (ADR 1240); it has no installation to sync back to.
/// </summary>
public sealed class OfflineOpenCommand(ILogger<OfflineOpenCommand> logger) : OfflineSurface.Command<OfflineOpenSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineOpenSettings settings, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(settings.CacheDirectory))
        {
            return await OpenLazyDirectoryAsync(settings.CacheDirectory!, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(settings.Cache))
        {
            return await OpenLazyNamedAsync(settings.Cache!, cancellationToken);
        }

        var path = settings.Path!;
        return Directory.Exists(path)
            ? await OpenLazyDirectoryAsync(path, cancellationToken)
            : await OpenArchiveAsync(Path.GetFullPath(path), settings, cancellationToken);
    }

    private async Task<int> OpenLazyDirectoryAsync(string directory, CancellationToken cancellationToken)
    {
        var full = Path.GetFullPath(directory);
        var cache = await OfflineLazyCache.TryOpenDirectoryAsync(full, OfflineSurface.OpenKeyEnvelopeAsync, cancellationToken)
            ?? throw new CliException($"'{full}' holds no intact offline cache (cache.json, store-key.p7m and store/store.json).");
        using (cache)
        {
            return await CompleteLazyOpenAsync(cache, cancellationToken);
        }
    }

    private async Task<int> OpenLazyNamedAsync(string query, CancellationToken cancellationToken)
    {
        var all = OfflineLazyCache.List(CliOfflinePaths.LazyCaches);
        var matches = Guid.TryParse(query, out var anchorId)
            ? all.Where(c => c.AnchorId == anchorId).ToList()
            : all.Where(c => string.Equals(c.AnchorName, query.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Name, query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            var available = all.Count == 0
                ? "No lazy cache is kept on this device."
                : "Kept copies: " + string.Join("; ", all.Select(c => $"{c.AnchorName} ({c.AnchorId})"));
            throw new CliException($"No lazy cache matches '{query}'. {available}");
        }

        if (matches.Count > 1)
        {
            throw new CliException(
                $"'{query}' matches more than one lazy cache; name it by anchor id: "
                + string.Join("; ", matches.Select(c => $"{c.AnchorName} ({c.AnchorId})")));
        }

        var identity = matches[0];
        var cache = await LazyCacheStores.OpenExistingAsync(CliOfflinePaths.LazyCaches, identity, cancellationToken)
            ?? throw new CliException($"The lazy cache '{identity.AnchorName}' is missing or could not be opened.");
        using (cache)
        {
            return await CompleteLazyOpenAsync(cache, cancellationToken);
        }
    }

    private async Task<int> CompleteLazyOpenAsync(OfflineLazyCache cache, CancellationToken cancellationToken)
    {
        if ((await cache.Store.ReadJournalAsync(cancellationToken)).Count == 0 && cache.Store.HasServerCurrent)
        {
            await cache.Store.PromoteServerCurrentToBaseAsync(cancellationToken);
        }

        var journal = await cache.Store.ReadJournalAsync(cancellationToken);
        var name = string.IsNullOrWhiteSpace(cache.Identity.AnchorName) ? cache.Identity.Name : cache.Identity.AnchorName;
        var state = new OfflineWorkspaceState(
            OfflineWorkspaceState.LazyCacheKind, name, cache.Identity.ApiRoot, cache.Directory,
            CallerEmail: cache.Identity.CallerEmail);
        state.Save();
        if (journal.Count > 0)
        {
            Logger.LogInformation("Resumed offline cache '{Name}' from {ApiRoot} with {Count} pending change(s).",
                name, state.ApiRoot, journal.Count);
        }
        else
        {
            Logger.LogInformation("Opened offline cache '{Name}' from {ApiRoot} for offline editing.", name, state.ApiRoot);
        }

        Logger.LogDebug("Lazy cache directory: {Directory}", cache.Directory);
        return 0;
    }

    private async Task<int> OpenArchiveAsync(string path, OfflineOpenSettings settings, CancellationToken cancellationToken)
    {
        ArchiveCover? claimed = null;
        SignedCover? signed;
        using (var probe = File.OpenRead(path))
        {
            try
            {
                signed = SealedArchiveReader.ReadSignedCover(probe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CliException($"The archive '{path}' could not be read: {e.Message}");
            }
        }

        if (signed is not null)
        {
            claimed = signed.Cover;
        }
        else
        {
            using var probe = File.OpenRead(path);
            claimed = SealedArchiveReader.PeekCover(probe);
        }

        if (claimed is null)
        {
            throw new CliException($"'{path}' is not a readable sealed .alcifra archive.");
        }

        if (claimed.Exporter is not null || claimed.Source is null)
        {
            throw new CliException(
                $"'{path}' is a source-exporter-signed road copy with no installation to sync to. It is read-only and cannot be edited or synced offline.");
        }

        var apiRoot = claimed.Source.ApiRoot;
        var explicitKeys = CliArchiveTrust.LoadSigningKeyFiles(settings.SigningKeys);
        var keys = CliArchiveTrust.Distinct([.. explicitKeys, .. CliArchiveTrust.LoadKeys(apiRoot)]);
        if (keys.Count == 0)
        {
            if (settings.TryOnlineCore(apiRoot) is { } core)
            {
                using var refreshLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                refreshLimit.CancelAfter(TimeSpan.FromSeconds(5));
                await CliArchiveTrust.RefreshAsync(core, apiRoot, Logger, refreshLimit.Token);
            }

            keys = CliArchiveTrust.Distinct([.. explicitKeys, .. CliArchiveTrust.LoadKeys(apiRoot)]);
        }

        if (keys.Count == 0)
        {
            throw new CliException(
                $"No archive signing keys are known for {apiRoot}. Sign in once (alcifra login --url {apiRoot}) to fetch them, "
                + "or pass --signing-key <certificate.pem>.");
        }

        ArchiveOpener.Opened opened;
        try
        {
            opened = await ArchiveOpener.OpenAsync(path, keys, cancellationToken);
        }
        catch (ArchiveForeignSignatureException) when (settings.TryOnlineCore(apiRoot) is { } core)
        {
            using var retryLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            retryLimit.CancelAfter(TimeSpan.FromSeconds(5));
            if (!await CliArchiveTrust.RefreshAsync(core, apiRoot, Logger, retryLimit.Token))
            {
                throw;
            }

            var refreshed = CliArchiveTrust.Distinct([.. explicitKeys, .. CliArchiveTrust.LoadKeys(apiRoot)]);
            opened = await ArchiveOpener.OpenAsync(path, refreshed, cancellationToken);
        }

        using var handle = opened.Handle;
        var metadata = await SyncMetadata.ReadAsync(opened.Storage, cancellationToken);
        if (metadata.Source is null || metadata.Capabilities.Count == 0)
        {
            Logger.LogWarning(
                "The archive carries no offline write-back metadata (sync/source.json, sync/capabilities.jsonl); edits will be refused. Export it again with a current client.");
        }

        var store = await ArchiveWorkingStores.OpenOrCreateAsync(CliOfflinePaths.WorkingStores, opened, cancellationToken);
        var storeRoot = ArchiveWorkingStores.DirectoryFor(CliOfflinePaths.WorkingStores, opened.Cover);
        var journal = await store.ReadJournalAsync(cancellationToken);
        var state = new OfflineWorkspaceState(
            OfflineWorkspaceState.ArchiveKind, opened.Name, apiRoot, storeRoot,
            ArchivePath: path, CallerEmail: opened.CallerEmail);
        state.Save();
        if (journal.Count > 0)
        {
            Logger.LogInformation("Resumed archive '{Name}' from {ApiRoot} with {Count} pending change(s).",
                opened.Name, apiRoot, journal.Count);
        }
        else
        {
            Logger.LogInformation("Opened archive '{Name}' from {ApiRoot} for offline editing.", opened.Name, apiRoot);
        }

        Logger.LogDebug("Working store: {Directory}", storeRoot);
        return 0;
    }
}

/// <summary>Reports the opened offline copy, its pending changes and its last sync (ADR 1246).</summary>
public sealed class OfflineStatusCommand(ILogger<OfflineStatusCommand> logger) : OfflineSurface.Command<OfflineSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var kind = workspace.State.Kind == OfflineWorkspaceState.LazyCacheKind ? "lazy cache" : "archive";
        Logger.LogInformation("{Name} ({Kind}) from {ApiRoot}", workspace.State.Name, kind, workspace.State.ApiRoot);
        Logger.LogInformation("Store: {Directory}", workspace.State.Directory);

        var rows = (await OfflineSurface.OpenSyncSession(workspace).ListChangesAsync(cancellationToken)).Rows;
        if (rows.Count == 0)
        {
            Logger.LogInformation("No pending changes.");
        }
        else
        {
            Logger.LogInformation(
                "Pending changes: {Total} ({Pending} clean, {Conflicted} conflicted, {Refused} refused, {Waiting} waiting).",
                rows.Count,
                rows.Count(r => r.State == "pending"),
                rows.Count(r => r.State == "conflicted"),
                rows.Count(r => r.State == "refused"),
                rows.Count(r => r.State == "waiting"));
        }

        if ((await OfflineSyncState.LoadAsync(workspace.Store, cancellationToken)).LastReport is { } report)
        {
            Logger.LogInformation(
                "Last sync {BatchId} at {CompletedAt:u}: {Applied} applied, {Conflicted} conflicted, {Refused} refused, {Waiting} waiting.",
                report.BatchId, report.CompletedAt, report.Applied, report.Conflicted, report.Refused, report.Waiting);
        }

        return ExitCodes.Success;
    }
}

public sealed class OfflineChangesSettings : OfflineSettings
{
}

/// <summary>
/// Lists the pending journal as one tab-separated row per atomic change on stdout (id, sequence, state, operation,
/// target, old value, new value, conflict/refusal code) — the data a script captures and the ids
/// <c>offline sync --change</c> and <c>offline resolve</c> take (ADR 1246).
/// </summary>
public sealed class OfflineChangesCommand(ILogger<OfflineChangesCommand> logger) : OfflineSurface.Command<OfflineChangesSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineChangesSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var rows = (await OfflineSurface.OpenSyncSession(workspace).ListChangesAsync(cancellationToken)).Rows;
        foreach (var row in rows)
        {
            // DATA output (ADR 0906): the change rows a script reads; the summary goes to the logger (stderr).
            OfflineSurface.WriteDataLine(string.Join('\t',
                row.Entry.IdempotencyKey.ToString("D"),
                row.Entry.Sequence.ToString(CultureInfo.InvariantCulture),
                OfflineSurface.Cell(row.State),
                OfflineSurface.Cell(row.Entry.Operation.ToString()),
                OfflineSurface.Cell(row.TargetName),
                OfflineSurface.Cell(row.OldValue),
                OfflineSurface.Cell(row.NewValue),
                OfflineSurface.Cell(OfflineSurface.StateDetail(row))));
        }

        Logger.LogInformation(
            "{Summary}",
            rows.Count == 0
                ? "No pending changes."
                : $"{rows.Count} change(s): {rows.Count(r => r.State == "pending")} clean, "
                  + $"{rows.Count(r => r.State == "conflicted")} conflicted, {rows.Count(r => r.State == "refused")} refused, "
                  + $"{rows.Count(r => r.State == "waiting")} waiting.");
        return ExitCodes.Success;
    }
}

public sealed class OfflineDiscardSettings : OfflineSettings
{
    [CommandArgument(0, "<CHANGE>")]
    [Description("The change to discard: its idempotency key or sequence number from `alcifra offline changes`.")]
    public required string Change { get; init; }

    [CommandOption("--no-cascade")]
    [Description("Keep changes that depend on this one, removing only their dependency on it.")]
    public bool NoCascade { get; init; }
}

/// <summary>Discards one pending change (keep the server's side), rebuilding the journal's hash chain (ADR 1246).</summary>
public sealed class OfflineDiscardCommand(ILogger<OfflineDiscardCommand> logger) : OfflineSurface.Command<OfflineDiscardSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineDiscardSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var entry = await OfflineSurface.FindEntryAsync(workspace.Store, settings.Change, cancellationToken);
        var remaining = await OfflineSurface.OpenSyncSession(workspace)
            .DiscardAsync(entry.IdempotencyKey, cascadeDependants: !settings.NoCascade, cancellationToken);
        Logger.LogInformation("Discarded change {Sequence} ({Operation}); {Remaining} pending change(s) remain.",
            entry.Sequence, entry.Operation, remaining.Rows.Count);
        return ExitCodes.Success;
    }
}

public sealed class OfflineSyncSettings : OfflineSettings
{
    [CommandOption("--change <ID>")]
    [Description("A pending change to include: its idempotency key or sequence number; repeat for several. Omitted: all clean pending changes.")]
    public string[] Changes { get; init; } = [];

    [CommandOption("--all")]
    [Description("Select every entry still in the journal, including conflicted and refused ones.")]
    public bool All { get; init; }

    public override ValidationResult Validate() => Changes.Length > 0 && All
        ? ValidationResult.Error("Name --change ids or --all, not both.")
        : ValidationResult.Success();
}

/// <summary>
/// Synchronises selected (or all clean pending) offline changes as ONE signed batch (ADR 1230, ADR 1246): resolves the
/// enrolled offline-signing card certificate, asks for the card PIN once for the batch, uploads, applies, and advances
/// the working store's base. Leaves conflicts and refusals pending and exits 1 when any remain.
/// </summary>
public sealed class OfflineSyncCommand(ILogger<OfflineSyncCommand> logger) : OfflineSurface.Command<OfflineSyncSettings>(logger)
{
    protected override async Task<int> RunAsync(CommandContext context, OfflineSyncSettings settings, CancellationToken cancellationToken)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync(cancellationToken);
        var sync = OfflineSurface.OpenSyncSession(workspace);
        var rows = (await sync.ListChangesAsync(cancellationToken)).Rows;
        var selected = new List<Guid>();
        if (settings.Changes.Length > 0)
        {
            foreach (var selection in settings.Changes)
            {
                var entry = await OfflineSurface.FindEntryAsync(workspace.Store, selection, cancellationToken);
                selected.Add(entry.IdempotencyKey);
            }
        }
        else if (settings.All)
        {
            selected.AddRange(rows.Select(r => r.Entry.IdempotencyKey));
            if (selected.Count == 0)
            {
                throw new CliException("Nothing to sync: the pending journal is empty.");
            }
        }
        else
        {
            selected.AddRange(rows.Where(r => r.State == "pending").Select(r => r.Entry.IdempotencyKey));
            if (selected.Count == 0)
            {
                throw new CliException(rows.Count == 0
                    ? "Nothing to sync: the pending journal is empty."
                    : "No clean pending changes to sync. Resolve the conflicted or refused changes first, or pass --change <id> / --all.");
            }
        }

        selected = [.. selected.Distinct()];
        var core = settings.RequireOnlineCore(workspace.State.ApiRoot);
        var key = await OfflineCliHost.SigningKeyResolver(core, Logger, cancellationToken);
        OfflineSyncRunResult result;
        var previousPrompt = CardSession.PinPrompt;
        CardSession.PinPrompt = OfflineSigning.PromptFor(Logger);
        try
        {
            result = await sync.SyncAsync(key, selected, core, cancellationToken);
        }
        finally
        {
            CardSession.PinPrompt = previousPrompt;
            CardSession.Close();
        }

        Logger.LogInformation(
            "Sync batch {BatchId}: {Applied} applied, {Conflicted} conflicted, {Refused} refused, {Waiting} waiting; {Pending} pending.",
            result.Batch.BatchId, result.Applied, result.Conflicted, result.Refused, result.Waiting, result.Pending);
        foreach (var row in result.Rows.Where(r => r.State is "conflicted" or "refused" or "waiting"))
        {
            Logger.LogWarning("  {State}: {Operation} {Target} ({Id}) {Detail}",
                row.State, row.Entry.Operation, row.TargetName, row.Entry.IdempotencyKey, OfflineSurface.StateDetail(row));
        }

        return result.Conflicted + result.Refused + result.Waiting > 0 ? ExitCodes.PartialFailure : ExitCodes.Success;
    }
}

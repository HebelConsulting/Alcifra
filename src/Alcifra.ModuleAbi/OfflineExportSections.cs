namespace Alcifra.ModuleAbi;

/// <summary>
/// One section a module contributes to an offline export (ABI 2.6, #2646): a path prefix inside the archive and the
/// writer that streams its entries there. The module answers for the CALLER's readable material only — membership is
/// the module's own fact, decided inside <paramref name="WriteAsync"/>.
/// </summary>
/// <param name="PathPrefix">
/// The section's directory inside the archive (for example <c>messages/</c>): every entry the writer opens lands
/// under it, and the archive records the section against it. A trailing slash is implied.
/// </param>
/// <param name="WriteAsync">Streams the entries, one at a time, through the writer the core hands it.</param>
public sealed record ModuleOfflineSection(
    string PathPrefix, Func<IModuleOfflineSectionWriter, CancellationToken, Task> WriteAsync);

/// <summary>
/// The writer the core hands a module for one section (ABI 2.6, #2646): ONE archive entry at a time, streamed end to
/// end — a transcript is sealed into the stream as it is built, never buffered whole and never returned as a blob.
/// </summary>
public interface IModuleOfflineSectionWriter
{
    /// <summary>
    /// Opens one entry under the section's prefix and returns its stream; the caller writes and closes it. The path
    /// is relative to the prefix and may not leave it — the core refuses a rooted path or any <c>..</c> segment.
    /// </summary>
    Task<Stream> BeginEntryAsync(string relativePath, CancellationToken cancellationToken = default);
}

/// <summary>The contribution question's context (ABI 2.6, #2646): whose offline copy this is, and the module's services.</summary>
/// <param name="Services">The module's scoped services, as for <see cref="ReaderCertificateContext"/>.</param>
/// <param name="CallerUserId">The person the offline copy belongs to — the only caller whose material may travel.</param>
public sealed record OfflineExportSectionContext(IServiceProvider Services, Guid CallerUserId);

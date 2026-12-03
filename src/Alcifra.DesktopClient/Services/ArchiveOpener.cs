using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient.Offline;
using Alcifra.SealedArchive;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Opens a <c>.alcifra</c> offline archive for browsing (ADR 0961, owner 2026-12-03): the signed cover verifies
/// against the installation's signing keys — cached at sign-in, so nothing live is needed — and the payload opens at
/// the ONE content funnel with the user's key, exactly as a sealed document does. The result is a workbench session
/// over <see cref="OfflineResponder"/>: every tab follows the server's links against the archive instead.
/// </summary>
public static class ArchiveOpener
{
    /// <summary>An opened archive: its workbench client, its name for the window, and the handle to close it with.</summary>
    /// <param name="ReconfirmAsync">
    /// Opens the archive's key envelope AGAIN — software key first, the card second, which is the PIN prompt. Called when
    /// the card returns (or before content re-renders after it left), so an archive asks for the PIN exactly where the
    /// live workbench does: the returning card is proven to be the key before anything comes back (owner, 2026-12-03).
    /// The sealed envelope bytes are kept for this; they are ciphertext, never the payload key.
    /// </param>
    public sealed record Opened(
        AlcifraApiClient Api, string Name, IDisposable Handle, Func<CancellationToken, Task> ReconfirmAsync);

    /// <summary>
    /// Opens <paramref name="path"/> under <paramref name="trustedSigningKeys"/> (the installation's public signing
    /// certificates, newest first). A cover that does not verify is refused by name, never opened; a payload addressed
    /// to a key this machine cannot reach is refused as "not for this key" by the reader itself.
    /// </summary>
    public static async Task<Opened> OpenAsync(string path, IReadOnlyList<X509Certificate2> trustedSigningKeys, CancellationToken cancellationToken = default) =>
        await OpenAsync(File.OpenRead(path), trustedSigningKeys, cancellationToken);

    /// <inheritdoc cref="OpenAsync(string, IReadOnlyList{X509Certificate2}, CancellationToken)"/>
    public static async Task<Opened> OpenAsync(Stream file, IReadOnlyList<X509Certificate2> trustedSigningKeys, CancellationToken cancellationToken = default)
    {
        byte[]? keyEnvelope = null;
        OpenedSealedArchive opened;
        try
        {
            opened = await SealedArchiveReader.OpenAsync(file, trustedSigningKeys, async (envelope, token) =>
            {
                // Kept for the RECONFIRM (card back → PIN again, as the live workbench asks): ciphertext addressed to the
                // archive's audience, never the payload key it opens.
                keyEnvelope = envelope;

                // The payload-key envelope is BARE CMS over a raw key — never a document — so it opens at the funnel's
                // RAW, SELF-ADDRESSED door: no session exists at the logon window, and the audience is the recipient
                // list the verified cover carries (ADR 0969/0961). Its bytes come back exactly as sealed; parsing
                // them as MIME is what once aborted the desktop mid-walk.
                return await EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, token);
            }, cancellationToken);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }

        var handle = new CompositeHandle(file, opened);
        var archive = await OfflineArchive.OpenAsync(new SealedArchiveStorage(opened));
        var api = AlcifraApiClient.FromArchive(new OfflineResponder(archive));
        return new Opened(api, opened.Cover.Name, handle, async ct =>
        {
            if (keyEnvelope is { } envelope)
            {
                _ = await EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, ct);
            }
        });
    }

    // The archive's payload, by the export-layout paths the responder asks for (ADR 0347).
    private sealed class SealedArchiveStorage(OpenedSealedArchive opened) : IArchiveStorage
    {
        public Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(opened.Read(path));
    }

    private sealed class CompositeHandle(Stream file, IDisposable opened) : IDisposable
    {
        public void Dispose()
        {
            opened.Dispose();
            file.Dispose();
        }
    }
}

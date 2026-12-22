using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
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
    /// <param name="Archive">The opened archive model, over its payload storage: the offline responder and the
    /// Messages tab read it.</param>
    /// <param name="CallerEmail">The exporting person's e-mail, matched against the archive's principals or its
    /// Messenger members; empty when the archive does not name them.</param>
    /// <param name="Audience">The keys the archive's payload key envelope is addressed to: there is no server here to
    /// say which keys are the user's, and the verified cover's recipients are the audience (ADR 0961/0969).</param>
    public sealed record Opened(
        AlcifraApiClient Api, string Name, IDisposable Handle, Func<CancellationToken, Task> ReconfirmAsync,
        OfflineArchive Archive, string CallerEmail, EnrolledKeysAnswer Audience,
        ArchiveCover Cover, IArchiveStorage Storage, IReadOnlyList<X509Certificate2> ReaderCertificates);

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
        var storage = new SealedArchiveStorage(opened);
        var archive = await OfflineArchive.OpenAsync(storage);
        var api = AlcifraApiClient.FromArchive(new OfflineResponder(archive));
        var readerCertificates = EnvelopeOpener.ReaderCertificatesFor(opened.Cover);
        var exporter = opened.Cover.Recipients.FirstOrDefault(r => r.Kind == ArchiveRecipientKind.Exporter)?.Label;
        var callerEmail = await CallerEmailAsync(archive, exporter, cancellationToken);
        var audience = keyEnvelope is null ? EnrolledKeysAnswer.Unknown : EnvelopeOpener.SelfAddressed(EnvelopeRecipients.Of(keyEnvelope));
        return new Opened(api, opened.Cover.Name, handle, async ct =>
        {
            if (keyEnvelope is { } envelope)
            {
                _ = await EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, ct);
            }
        }, archive, callerEmail, audience, opened.Cover, storage, readerCertificates);
    }

    // The exporting person's e-mail: the archive's principals carry every referenced user's e-mail, and the
    // Messenger transcript repeats them in its members; the cover names the exporter by display name (#2646).
    internal static async Task<string> CallerEmailAsync(OfflineArchive archive, string? exporterLabel, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(exporterLabel))
        {
            return string.Empty;
        }

        if (await archive.Storage.ReadAsync("principals/principals.json", cancellationToken) is { } principalsBytes)
        {
            try
            {
                using var principals = JsonDocument.Parse(principalsBytes);
                if (EmailOf(principals.RootElement, "users", exporterLabel) is { Length: > 0 } email)
                {
                    return email;
                }
            }
            catch (JsonException)
            {
                // A malformed principals file leaves the Messenger section as the next source; no e-mail then.
            }
        }

        if (await archive.Storage.ReadAsync("messages/index.jsonl", cancellationToken) is { } messagesBytes)
        {
            try
            {
                foreach (var line in Encoding.UTF8.GetString(messagesBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    using var row = JsonDocument.Parse(line);
                    if (row.RootElement.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var member in members.EnumerateArray())
                        {
                            if (string.Equals(Text(member, "displayName"), exporterLabel, StringComparison.OrdinalIgnoreCase)
                                && Text(member, "email") is { Length: > 0 } email)
                            {
                                return email;
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // The Messenger section cannot be read; no caller e-mail is known.
            }
        }

        return string.Empty;
    }

    private static string EmailOf(JsonElement root, string property, string displayName)
    {
        if (!root.TryGetProperty(property, out var users) || users.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        foreach (var user in users.EnumerateArray())
        {
            if (string.Equals(Text(user, "displayName"), displayName, StringComparison.OrdinalIgnoreCase)
                && Text(user, "email") is { Length: > 0 } email)
            {
                return email;
            }
        }

        return string.Empty;
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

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

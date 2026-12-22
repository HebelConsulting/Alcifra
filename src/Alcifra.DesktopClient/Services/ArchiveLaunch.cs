using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient.Offline;
using Alcifra.SealedArchive;
using Alcifra.SealedArchive.Errors;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Opens an <c>.alcifra</c> for browsing from ANY entry point — the logon window's button, a path on the command line
/// (the OS association) or a macOS file-activation event (owner, 2026-12-03). One flow: the cover is verified against
/// the signing keys cached for the profiles this machine knows, the payload opens with the user's key, and the archive
/// window shows.
/// </summary>
public static class ArchiveLaunch
{
    /// <summary>An <c>.alcifra</c> path the process was LAUNCHED with (an OS file association), or null: App opens it
    /// after the logon window shows, exactly as the logon window's own button would.</summary>
    public static string? PendingArgument { get; private set; }

    /// <summary>Reads the launch arguments once, before the UI starts (Program.Main): a double-clicked archive arrives
    /// as an argument — the file association's alternative to signing in (owner, 2026-12-03).</summary>
    public static void TakeLaunchArguments(string[] args) =>
        PendingArgument = args.FirstOrDefault(path =>
            path.EndsWith(FileAssociation.Extension, StringComparison.OrdinalIgnoreCase) && File.Exists(path));

    /// <summary>The pending path, handed to the logon window once — it OFFERS the archive (owner, 2026-12-03: a launch
    /// must leave the logon window usable, so the language can be chosen before the PIN prompt) — and forgotten.</summary>
    public static string? TakePendingArgument()
    {
        var taken = PendingArgument;
        PendingArgument = null;
        return taken;
    }

    /// <summary>Opens the archive and shows its window; failures are worded, never thrown at the UI thread.</summary>
    /// <param name="owner">The window a failure is reported over; null shows the notice standalone.</param>
    public static async Task OpenAndShowAsync(string path, Avalonia.Controls.Window? owner = null)
    {
        try
        {
            if (await OpenAsync(path) is { } opened)
            {
                App.ShowArchiveWindow(opened);
            }
            else if (owner is not null && await TrustExporterAndOpenAsync(path, owner) is { } trusted)
            {
                App.ShowArchiveWindow(trusted);
            }
            else
            {
                await NoticeAsync(ForeignMessage(path), owner);
            }
        }
        catch (OperationCanceledException)
        {
            // The user cancelled the key's PIN prompt: their decision, not a failure (ADR 0967).
        }
        catch (Exception e) when (e is SealedArchiveException or ArchiveFormatException or ArchiveCoverTamperedException
            or Alcifra.ApiClient.EnvelopeNotOpenedException or CryptographicException or IOException
            or FormatException or Alcifra.ApiClient.Offline.OfflineArchiveException)
        {
            // FormatException included deliberately: a payload that does not parse as the container it claims is a
            // NAMED refusal of the open, not a defect to crash on — it took the desktop down once mid-walk.
            await NoticeAsync(e.Message, owner);
        }
    }

    /// <summary>The refusal when no cached signing key verifies the cover: what the client KNOWS is only that. The
    /// archive CLAIMS a source, so the message names it as a claim and gives the one next step — sign in to that
    /// installation once, and the client keeps its signing keys. The peek is UNVERIFIED and only words the message;
    /// the trust decision stays "sign in and let the server say which keys are its own" (ADR 0961).</summary>
    private static string ForeignMessage(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (SealedArchiveReader.PeekCover(stream) is { } cover)
            {
                if (cover.Source is { } source)
                {
                    return string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        Alcifra.Localization.Strings.Get("LogonArchiveForeignSource"),
                        source.ApiRoot, source.TenantName);
                }

                if (cover.Exporter is { } exporter)
                {
                    return string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        Alcifra.Localization.Strings.Get("LogonArchiveForeignExporter"),
                        exporter.Name, exporter.SourceSystem, exporter.CertificateThumbprint);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file that cannot be reopened still gets the fixed refusal, which is also true.
        }

        return Alcifra.Localization.Strings.Get("LogonArchiveForeign");
    }

    /// <summary>The opened archive, or null when NO profile's cached signing keys verify its cover (an installation
    /// this machine has never signed in to). The one key story: verify first, open second — a cover that does not
    /// verify is never opened.</summary>
    /// <remarks>
    /// <b>Streamed, never slurped.</b> The cover is probed from a read-only FILE stream (two small entries), and the
    /// winning profile's stream is handed straight to the reader, which decrypts ONE payload file per read. An archive
    /// is therefore never resident as a whole: an earlier version read the entire file into memory up front, so an
    /// 85 MB copy cost 85 MB for the session and a multi-gigabyte one could not be opened at all (owner, 2026-12-03).
    /// </remarks>
    public static async Task<ArchiveOpener.Opened?> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        SignedCover? signed;
        try
        {
            using var probe = File.OpenRead(path);
            signed = SealedArchiveReader.ReadSignedCover(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (signed is null)
        {
            return null;
        }

        // An exporter-signed archive is trusted only by pinned exporter keys, an installation-signed one only by
        // cached installation signing keys — the two trust domains never stand in for each other.
        List<IReadOnlyList<X509Certificate2>> keySets = signed.Cover.Exporter is not null
            ? (ArchiveExporterTrust.TrustedKeys() is { Count: > 0 } pinned ? [pinned] : [])
            : [.. ArchiveSigningKeysCache.AllCached()];

        foreach (var keys in keySets)
        {
            try
            {
                using var probe = File.OpenRead(path);
                SealedArchiveReader.ReadCover(probe, keys);
            }
            catch (SealedArchiveException)
            {
                continue;   // not this signer's archive (a foreign or tampered cover)
            }

            return await ArchiveOpener.OpenAsync(File.OpenRead(path), keys, cancellationToken);
        }

        return null;
    }

    /// <summary>Whether the archive's signed cover names a source exporter (readable without trust, for the prompt).</summary>
    public static bool IsExporterArchive(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return SealedArchiveReader.ReadSignedCover(stream)?.Cover.Exporter is not null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Trust-on-first-open for a source-exporter-signed archive (ADR 1231, slice 2): ask the person with the signer's
    // thumbprint, pin the public key on consent, then open through the ordinary strict path. No owner means no one to
    // ask, so the strict refusal stands (ADR 1162).
    private static async Task<ArchiveOpener.Opened?> TrustExporterAndOpenAsync(string path, Avalonia.Controls.Window owner)
    {
        SignedCover? signed;
        try
        {
            using var stream = File.OpenRead(path);
            signed = SealedArchiveReader.ReadSignedCover(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (signed?.Cover.Exporter is not { } exporter)
        {
            return null;
        }

        var message = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            Alcifra.Localization.Strings.Get("ArchiveExporterTrustMessage"),
            exporter.Name, exporter.SourceSystem, exporter.CertificateThumbprint);
        var dialog = new Views.ConfirmDialog(message, Alcifra.Localization.Strings.Get("ArchiveExporterTrustAccept"))
        {
            Title = Alcifra.Localization.Strings.Get("ArchiveExporterTrustTitle"),
        };
        if (await dialog.ShowDialog<bool>(owner) != true)
        {
            return null;
        }

        ArchiveExporterTrust.Pin(signed.Signer, exporter);
        return await OpenAsync(path);
    }

    private static async Task NoticeAsync(string message, Avalonia.Controls.Window? owner)
    {
        var dialog = Views.ConfirmDialog.Notice(
            Alcifra.Localization.Strings.Get("LogonOpenArchive"), message, Alcifra.Localization.Strings.Get("Ok"));
        if (owner is not null)
        {
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
        }
    }
}

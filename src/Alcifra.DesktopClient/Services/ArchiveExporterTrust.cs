using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient.Offline;
using Alcifra.SealedArchive;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The desktop's pinned source-exporter keys (ADR 1231, slice 2): public certificates pinned on first open after the
/// person consents, in one file beside the offline working stores. The verification itself lives in the shared store;
/// this names the machine path and logs an unreadable store rather than failing the open.
/// </summary>
public static class ArchiveExporterTrust
{
    /// <summary>Overridable so tests never write into the real app-data folder.</summary>
    public static string FilePath { get; set; } = Path.Combine(DesktopPaths.LocalAppData, "offline", "pinned-archive-exporters.json");

    public static IReadOnlyList<X509Certificate2> TrustedKeys()
    {
        try
        {
            return PinnedArchiveExporters.Load(FilePath).TrustedKeys;
        }
        catch (OfflineArchiveException e)
        {
            DesktopLog.Warn("The pinned exporter keys could not be read: {Reason}", e.Message);
            return [];
        }
    }

    public static void Pin(X509Certificate2 signer, ArchiveSourceExporter exporter)
    {
        var store = PinnedArchiveExporters.Load(FilePath);
        store.Pin(signer, exporter.Name, exporter.SourceSystem);
        DesktopLog.Info("Pinned source exporter {Exporter} ({SourceSystem}), certificate {Thumbprint}",
            exporter.Name, exporter.SourceSystem, exporter.CertificateThumbprint);
    }
}

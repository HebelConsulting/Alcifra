using Alcifra.Presentation;

namespace Alcifra.ApiClient.ClientDiagnostics;

/// <summary>What the server asks for, as the <c>client-diagnostics</c> resource states it (#2684, ADR 1146).</summary>
public sealed record ClientDiagnosticsPolicy(
    ClientDiagnosticLevel Level,
    bool Forced,
    bool MaySilence,
    int MaxEntriesPerRequest,
    int MaxRequestBytes,
    string UploadHref)
{
    /// <summary>The server asked for nothing: no rel, or a level of Off.</summary>
    public static readonly ClientDiagnosticsPolicy Disabled =
        new(ClientDiagnosticLevel.Off, Forced: false, MaySilence: true,
            MaxEntriesPerRequest: ClientDiagnosticsLimits.MaxEntriesPerRequest,
            MaxRequestBytes: ClientDiagnosticsLimits.MaxRequestBytes,
            UploadHref: string.Empty);

    public bool Enabled => Level != ClientDiagnosticLevel.Off && UploadHref.Length > 0;
}

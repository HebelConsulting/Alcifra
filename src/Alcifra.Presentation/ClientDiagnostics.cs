namespace Alcifra.Presentation;

/// <summary>
/// How much of a client's log the server asks for (#2684, ADR 1146). The tenant's level is the default; a user may
/// carry an override, and an administrator may FORCE one. The order is the log severity order, so "at or above"
/// comparisons read as the numbers do.
/// </summary>
public enum ClientDiagnosticLevel
{
    /// <summary>Nothing is collected: the <c>client-diagnostics</c> rel is absent from <c>whoami</c>.</summary>
    Off = 0,
    Debug = 1,
    Information = 2,
    Warning = 3,
    Error = 4,
}

/// <summary>
/// The bounds a client must respect when it sends its log, shared so the server enforces the same numbers the clients
/// state in their notices (#2684, ADR 1146). The batch cap is per request; the per-user cap is what the server KEEPS,
/// and an upload that would pass it is refused rather than silently trimmed.
/// </summary>
public static class ClientDiagnosticsLimits
{
    public const int MaxEntriesPerRequest = 500;

    /// <summary>The cap on the UNCOMPRESSED JSON body of one upload, in bytes.</summary>
    public const int MaxRequestBytes = 256 * 1024;

    public const int MaxEntriesPerUser = 20_000;

    public const int RetentionDays = 14;
}

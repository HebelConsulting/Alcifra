using Alcifra.Presentation;

namespace Alcifra.ApiClient.ClientDiagnostics;

/// <summary>
/// One captured log line, as a client buffers it and sends it in a batch (#2684, ADR 1146). The level is the shared
/// <see cref="ClientDiagnosticLevel"/>; the wire shape names each field the server reads.
/// </summary>
public sealed record ClientDiagnosticEntry(DateTimeOffset Time, ClientDiagnosticLevel Level, string Category, string Message, string? Exception)
{
    public object ToWire(string kind, string version, Guid instanceId) => new
    {
        clientTimestamp = Time,
        level = (int)Level,
        category = Category,
        message = Message,
        exception = Exception,
        clientKind = kind,
        clientVersion = version,
        instanceId,
    };
}

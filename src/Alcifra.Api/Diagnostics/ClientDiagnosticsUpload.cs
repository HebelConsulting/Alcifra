namespace Alcifra.Api.Diagnostics;

/// <summary>The body of one client-log upload (#2684, ADR 1146): a batch, bounded by
/// <see cref="Alcifra.Presentation.ClientDiagnosticsLimits"/>.</summary>
public class ClientDiagnosticsUpload
{
    public List<Entry> Entries { get; set; } = [];

    public class Entry
    {
        public DateTimeOffset ClientTimestamp { get; set; }
        public int Level { get; set; }
        public string? Category { get; set; }
        public string? Message { get; set; }
        public string? Exception { get; set; }
        public string? ClientKind { get; set; }
        public string? ClientVersion { get; set; }
        public string? DeviceLabel { get; set; }
        public Guid InstanceId { get; set; }
        public string? CorrelationId { get; set; }
    }
}

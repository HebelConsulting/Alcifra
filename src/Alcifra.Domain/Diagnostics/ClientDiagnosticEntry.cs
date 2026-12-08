using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.Diagnostics;

/// <summary>
/// One line a client sent about itself (#2684, ADR 1146): what went wrong on the phone, the desktop or the web, as much
/// of it as the tenant's level asked for. Written by the upload door, read only by an administrator, and deleted by the
/// retention sweep — nothing ever EDITS one.
/// </summary>
/// <remarks>
/// <b>Deliberately NOT concurrency-tracked</b> (ADR 0878's exemption, confirmed by the owner when the schema was
/// approved, 2026-12-08): an entry is append-only and machine-written — no client or administrator ever PUTs one back,
/// so an ETag/If-Match on a row nobody edits would be a promise with no reader. Its whole lifetime is one INSERT and,
/// eventually, one age-based DELETE.
/// </remarks>
public class ClientDiagnosticEntry : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>Who sent it — taken from the caller's token, never from the request body.</summary>
    public Guid UserId { get; set; }

    /// <summary>The server's clock when the batch arrived; the retention sweep deletes by this.</summary>
    public DateTimeOffset ReceivedAt { get; set; }

    /// <summary>The client's own clock for the event — stored untrusted, because a device clock is not evidence.</summary>
    public DateTimeOffset ClientTimestamp { get; set; }

    /// <summary>The values are <c>Alcifra.Presentation.ClientDiagnosticLevel</c>; Domain stays dependency-free.</summary>
    public int Level { get; set; }

    /// <summary>The logger category or area the line came from ("Messenger", "Http", a component name).</summary>
    public required string Category { get; set; }

    public required string Message { get; set; }

    /// <summary>The exception's type and stack, when the line is one.</summary>
    public string? Exception { get; set; }

    /// <summary>"mobile", "desktop" or "web".</summary>
    public required string ClientKind { get; set; }

    public required string ClientVersion { get; set; }

    /// <summary>A person-readable device label the client chose ("iPhone 14 Pro Max"); never an identifier.</summary>
    public string? DeviceLabel { get; set; }

    /// <summary>Generated per install by the client, so one device's lines group without a device registry.</summary>
    public Guid InstanceId { get; set; }

    /// <summary>A server request id the client saw (from a 5xx body), tying a client line to the server's own log.</summary>
    public string? CorrelationId { get; set; }
}

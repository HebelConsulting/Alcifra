using System.Security.Cryptography;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The shared per-item base fingerprint of offline write-back (ADR 1230 slice 3): client and server compute the same
/// SHA-256 over the canonical state of one atomic item (one index field, annotation, chat message, tag or reference),
/// so the server can tell an unchanged item from a conflicting same-item server change.
/// </summary>
public static class OfflineSyncFingerprint
{
    /// <summary>The base state of an item that did not exist (a create; a tag/reference not yet present).</summary>
    public const string Absent = "absent";

    public static string IndexField(IReadOnlyList<string>? values) =>
        Hash(new { values = values ?? [] });

    public static string Annotation(
        int pageIndex, int kind, double positionX, double positionY, double? width, double? height,
        string? points, string text, string color, AnnotationTextStylePayload? textStyle) =>
        Hash(new { pageIndex, kind, positionX, positionY, width, height, points, text, color, textStyle });

    public static string Annotation(AnnotationPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return Annotation(payload.PageIndex, payload.Kind, payload.PositionX, payload.PositionY,
            payload.Width, payload.Height, payload.Points, payload.Text, payload.Color, payload.TextStyle);
    }

    public static string ChatMessage(string body, Guid? parentMessageId) =>
        Hash(new { body, parentMessageId });

    public static string Tag(bool present, string? tag) =>
        Hash(new { present, tag });

    public static string Reference(bool present, Guid? targetDocumentId) =>
        Hash(new { present, targetDocumentId });

    /// <summary>The normalised tag spelling the server's <c>TagSetWriter</c> stores (trimmed, lowercase, 1..100 chars).</summary>
    public static string NormalizeTag(string? tag)
    {
        var normalized = (tag ?? string.Empty).Trim().ToLowerInvariant();
        return normalized.Length is > 0 and <= 100 ? normalized : string.Empty;
    }

    private static string Hash<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, SyncJson.Options)));
}

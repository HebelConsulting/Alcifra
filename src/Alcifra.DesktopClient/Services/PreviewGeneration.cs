using Alcifra.Presentation;

namespace Alcifra.DesktopClient.Services;

/// <summary>A preview the device generated, for the offline copy that holds the version (ADR 1270 §1/§2).</summary>
public sealed record PreviewGeneration(
    Guid VersionId, OfficePreviewSource Source, byte[] Content, string FileExtension, string ContentType);

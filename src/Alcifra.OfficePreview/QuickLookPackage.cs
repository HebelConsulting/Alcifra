using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Alcifra.OfficePreview;

internal readonly record struct RelTarget(string Path, string Type);

internal sealed record EmbeddedImage(byte[] Bytes, string ContentType);

/// <summary>
/// A checked zip container (OOXML/ODF) read within <see cref="QuickLookOptions"/>: bounded entry reads (no zip
/// bomb can inflate past the caps), XML through a reader with DTDs prohibited and no resolver (no external entity
/// or network), images capped in size and count, and OPC relationships resolved relative to their part.
/// </summary>
internal sealed class QuickLookPackage : IDisposable
{
    private readonly ZipArchive _archive;
    private readonly QuickLookOptions _options;
    private readonly Dictionary<string, ZipArchiveEntry> _entries;
    private int _images;

    private QuickLookPackage(ZipArchive archive, QuickLookOptions options, Dictionary<string, ZipArchiveEntry> entries)
    {
        _archive = archive;
        _options = options;
        _entries = entries;
    }

    public static QuickLookPackage? Open(byte[] bytes, QuickLookOptions options)
    {
        if (bytes.Length == 0 || bytes.Length > options.MaxInputBytes)
        {
            return null;
        }

        try
        {
            var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read, leaveOpen: false);
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            var count = 0;
            foreach (var entry in archive.Entries)
            {
                if (++count > options.MaxEntries)
                {
                    archive.Dispose();
                    return null;
                }

                total += entry.Length;
                if (total > options.MaxUncompressedBytes)
                {
                    archive.Dispose();
                    return null;
                }

                entries[Normalize(entry.FullName)] = entry;
            }

            return new QuickLookPackage(archive, options, entries);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    public bool Contains(string path) => _entries.ContainsKey(Normalize(path));

    public byte[]? ReadEntryBytes(string path, long maxBytes)
    {
        if (!_entries.TryGetValue(Normalize(path), out var entry))
        {
            return null;
        }

        if (entry.Length > maxBytes)
        {
            throw new QuickLookLimitException($"part '{path}' is larger than the allowed bound");
        }

        using var stream = entry.Open();
        using var buffer = new MemoryStream((int)Math.Min(entry.Length, 1 << 20));
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new QuickLookLimitException($"part '{path}' inflated past its allowed bound");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    public string? ReadText(string path)
    {
        var bytes = ReadEntryBytes(path, _options.MaxXmlBytes);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Reads an XML part with DTDs prohibited and no resolver; null when absent or malformed.</summary>
    public XDocument? ReadXml(string path)
    {
        var bytes = ReadEntryBytes(path, _options.MaxXmlBytes);
        if (bytes is null)
        {
            return null;
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = _options.MaxXmlCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CloseInput = true,
        };
        try
        {
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(stream, settings);
            // safe-xml-exempt: leaf without Application ref; this reader prohibits DTDs and sets no resolver (ADR 1269 §3)
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>Reads an embedded image within the size and count caps; null (skip it) when over a cap or absent.</summary>
    public EmbeddedImage? ReadImage(string path, double maxWidthPt = 0)
    {
        var normalized = Normalize(path);
        if (!_entries.TryGetValue(normalized, out var entry) || entry.Length == 0 || entry.Length > _options.MaxImageBytes || _images >= _options.MaxImages)
        {
            return null;
        }

        var bytes = ReadEntryBytes(normalized, _options.MaxImageBytes);
        if (bytes is null)
        {
            return null;
        }

        _images++;
        return new EmbeddedImage(bytes, ContentTypeFor(normalized));
    }

    /// <summary>The part's OPC relationships (id → resolved target path and type), empty when it has none.</summary>
    public IReadOnlyDictionary<string, RelTarget> Relationships(string partPath)
    {
        var result = new Dictionary<string, RelTarget>(StringComparer.Ordinal);
        var slash = partPath.LastIndexOf('/');
        var directory = slash >= 0 ? partPath[..slash] : string.Empty;
        var file = slash >= 0 ? partPath[(slash + 1)..] : partPath;
        var relsPath = (directory.Length > 0 ? $"{directory}/" : string.Empty) + $"_rels/{file}.rels";
        if (ReadXml(relsPath) is not { Root: { } root })
        {
            return result;
        }

        foreach (var rel in root.Elements().Where(element => element.Name.LocalName == "Relationship"))
        {
            var id = rel.AttributeValue("Id");
            var target = rel.AttributeValue("Target");
            if (id is null || target is null || rel.AttributeValue("TargetMode") is "External")
            {
                continue;
            }

            result[id] = new RelTarget(ResolvePart(partPath, target), rel.AttributeValue("Type") ?? string.Empty);
        }

        return result;
    }

    public static string ResolvePart(string sourcePart, string target)
    {
        var unescaped = target;
        try
        {
            unescaped = Uri.UnescapeDataString(target);
        }
        catch (UriFormatException)
        {
            // Keep the raw target — a malformed escape simply will not name an entry.
        }

        if (unescaped.StartsWith('/'))
        {
            return Normalize(unescaped.TrimStart('/'));
        }

        var slash = sourcePart.LastIndexOf('/');
        var directory = slash >= 0 ? sourcePart[..(slash + 1)] : string.Empty;
        return Normalize(directory + unescaped);
    }

    public static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var segment in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(segment);
        }

        return string.Join('/', parts);
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => "image/jpeg",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".tif" or ".tiff" => "image/tiff",
        ".emf" or ".wmf" or ".svg" => "image/x-unknown",
        _ => "application/octet-stream",
    };

    public void Dispose() => _archive.Dispose();
}

/// <summary>Local-name XML helpers: OOXML and ODF carry many namespaces and only the local name matters here.</summary>
internal static class QuickLookXml
{
    public static bool Is(this XElement element, string localName) => element.Name.LocalName == localName;

    public static XElement? Child(this XElement element, string localName) =>
        element.Elements().FirstOrDefault(child => child.Name.LocalName == localName);

    public static IEnumerable<XElement> Children(this XElement element, string localName) =>
        element.Elements().Where(child => child.Name.LocalName == localName);

    // Named All, never Descendants: XElement.Descendants(XName) is an instance method and a string argument would
    // bind to it (no namespace), silently matching nothing in a namespaced document.
    public static IEnumerable<XElement> All(this XElement element, string localName) =>
        element.Descendants().Where(child => child.Name.LocalName == localName);

    public static string? AttributeValue(this XElement element, string localName) =>
        element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == localName)?.Value;

    /// <summary>The text of a WordprocessingML paragraph or run: every <c>t</c> descendant concatenated.</summary>
    public static string WordText(this XElement element) =>
        string.Concat(element.All("t").Select(t => t.Value));
}

using System.Text;
using System.Text.Json;

namespace Alcifra.OfficePreview;

/// <summary>
/// The wire form of a <see cref="QuickLookDocument"/> (ADR 1270 §2): the page model, text included, stored in the
/// offline cache so the second offline open repeats neither the parse nor the layout and find still has words.
/// Written and read by hand (no reflection) so the trimmed phone keeps it.
/// </summary>
public static class QuickLookSerializer
{
    private const int FormatVersion = 1;
    private const string ContentTypeName = "application/vnd.alcifra.quicklook+json";

    /// <summary>The file extension the cache names a stored quick-look page model with; its row carries the contentType.</summary>
    public const string FileExtension = ".ql";

    /// <summary>The content type recorded for a stored quick-look page model.</summary>
    public const string ContentType = ContentTypeName;

    /// <summary>Serialises a page model to UTF-8 JSON.</summary>
    public static byte[] ToJsonBytes(QuickLookDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", FormatVersion);
            if (document.Title is not null)
            {
                writer.WriteString("title", document.Title);
            }

            writer.WriteBoolean("truncated", document.Truncated);
            writer.WriteStartArray("pages");
            foreach (var page in document.Pages)
            {
                WritePage(writer, page);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Reads a stored page model, or null when the bytes are not a quick-look model this reader understands.</summary>
    public static QuickLookDocument? FromJsonBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out var format) || format.GetInt32() != FormatVersion
                || !root.TryGetProperty("pages", out var pagesElement) || pagesElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var pages = new List<QuickLookPage>();
            foreach (var pageElement in pagesElement.EnumerateArray())
            {
                pages.Add(ReadPage(pageElement));
            }

            var title = root.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String
                ? titleElement.GetString()
                : null;
            var truncated = root.TryGetProperty("truncated", out var truncatedElement)
                && truncatedElement.ValueKind == JsonValueKind.True;
            return new QuickLookDocument(pages, truncated, title);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The page model's text (every run of every text line), for the offline search index.</summary>
    public static string Text(QuickLookDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var text = new StringBuilder();
        foreach (var page in document.Pages)
        {
            foreach (var line in page.Elements.OfType<QuickLookTextLine>())
            {
                foreach (var run in line.Runs)
                {
                    text.Append(run.Text);
                }

                text.Append('\n');
            }
        }

        return text.ToString();
    }

    private static void WritePage(Utf8JsonWriter writer, QuickLookPage page)
    {
        writer.WriteStartObject();
        writer.WriteNumber("width", page.Width);
        writer.WriteNumber("height", page.Height);
        writer.WriteStartArray("elements");
        foreach (var element in page.Elements)
        {
            writer.WriteStartObject();
            switch (element)
            {
                case QuickLookTextLine line:
                    writer.WriteString("kind", "text");
                    writer.WriteNumber("x", line.X);
                    writer.WriteNumber("y", line.Y);
                    writer.WriteNumber("width", line.Width);
                    writer.WriteNumber("height", line.Height);
                    writer.WriteStartArray("runs");
                    foreach (var run in line.Runs)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("text", run.Text);
                        writer.WriteNumber("x", run.XOffset);
                        writer.WriteNumber("width", run.Width);
                        writer.WriteStartObject("style");
                        WriteNullableString(writer, "fontFamily", run.Style.FontFamily);
                        writer.WriteNumber("fontSize", run.Style.FontSize);
                        writer.WriteBoolean("bold", run.Style.Bold);
                        writer.WriteBoolean("italic", run.Style.Italic);
                        writer.WriteBoolean("underline", run.Style.Underline);
                        writer.WriteBoolean("strikethrough", run.Style.Strikethrough);
                        WriteNullableString(writer, "color", run.Style.Color);
                        WriteNullableString(writer, "highlight", run.Style.Highlight);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    break;
                case QuickLookRectangle rectangle:
                    writer.WriteString("kind", "rectangle");
                    writer.WriteNumber("x", rectangle.X);
                    writer.WriteNumber("y", rectangle.Y);
                    writer.WriteNumber("width", rectangle.Width);
                    writer.WriteNumber("height", rectangle.Height);
                    WriteNullableString(writer, "fill", rectangle.Fill);
                    WriteNullableString(writer, "stroke", rectangle.Stroke);
                    writer.WriteNumber("strokeWidth", rectangle.StrokeWidth);
                    break;
                case QuickLookLine line:
                    writer.WriteString("kind", "line");
                    writer.WriteNumber("x1", line.X1);
                    writer.WriteNumber("y1", line.Y1);
                    writer.WriteNumber("x2", line.X2);
                    writer.WriteNumber("y2", line.Y2);
                    writer.WriteString("stroke", line.Stroke);
                    writer.WriteNumber("strokeWidth", line.StrokeWidth);
                    break;
                case QuickLookImage image:
                    writer.WriteString("kind", "image");
                    writer.WriteNumber("x", image.X);
                    writer.WriteNumber("y", image.Y);
                    writer.WriteNumber("width", image.Width);
                    writer.WriteNumber("height", image.Height);
                    writer.WriteString("contentType", image.ContentType);
                    writer.WriteBase64String("bytes", image.Bytes);
                    break;
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static QuickLookPage ReadPage(JsonElement element)
    {
        var width = element.GetProperty("width").GetDouble();
        var height = element.GetProperty("height").GetDouble();
        var elements = new List<QuickLookElement>();
        if (element.TryGetProperty("elements", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (ReadElement(item) is { } read)
                {
                    elements.Add(read);
                }
            }
        }

        return new QuickLookPage(width, height, elements);
    }

    private static QuickLookElement? ReadElement(JsonElement element)
    {
        var kind = element.TryGetProperty("kind", out var kindElement) ? kindElement.GetString() : null;
        switch (kind)
        {
            case "text":
                var runs = new List<QuickLookRun>();
                if (element.TryGetProperty("runs", out var runsElement) && runsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var runElement in runsElement.EnumerateArray())
                    {
                        var style = ReadStyle(runElement.GetProperty("style"));
                        runs.Add(new QuickLookRun(
                            runElement.GetProperty("text").GetString() ?? string.Empty,
                            style,
                            runElement.GetProperty("x").GetDouble(),
                            runElement.GetProperty("width").GetDouble()));
                    }
                }

                return new QuickLookTextLine(
                    element.GetProperty("x").GetDouble(),
                    element.GetProperty("y").GetDouble(),
                    element.GetProperty("width").GetDouble(),
                    element.GetProperty("height").GetDouble(),
                    runs);
            case "rectangle":
                return new QuickLookRectangle(
                    element.GetProperty("x").GetDouble(),
                    element.GetProperty("y").GetDouble(),
                    element.GetProperty("width").GetDouble(),
                    element.GetProperty("height").GetDouble(),
                    OptionalString(element, "fill"),
                    OptionalString(element, "stroke"),
                    OptionalDouble(element, "strokeWidth"));
            case "line":
                return new QuickLookLine(
                    element.GetProperty("x1").GetDouble(),
                    element.GetProperty("y1").GetDouble(),
                    element.GetProperty("x2").GetDouble(),
                    element.GetProperty("y2").GetDouble(),
                    element.GetProperty("stroke").GetString() ?? "#000000",
                    OptionalDouble(element, "strokeWidth"));
            case "image":
                return new QuickLookImage(
                    element.GetProperty("x").GetDouble(),
                    element.GetProperty("y").GetDouble(),
                    element.GetProperty("width").GetDouble(),
                    element.GetProperty("height").GetDouble(),
                    element.GetProperty("bytes").GetBytesFromBase64(),
                    element.GetProperty("contentType").GetString() ?? "application/octet-stream");
            default:
                return null;
        }
    }

    private static QuickLookTextStyle ReadStyle(JsonElement element) => new(
        OptionalString(element, "fontFamily"),
        OptionalDouble(element, "fontSize", 11),
        OptionalBool(element, "bold"),
        OptionalBool(element, "italic"),
        OptionalBool(element, "underline"),
        OptionalBool(element, "strikethrough"),
        OptionalString(element, "color"),
        OptionalString(element, "highlight"));

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double OptionalDouble(JsonElement element, string name, double fallback = 0) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : fallback;

    private static bool OptionalBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}

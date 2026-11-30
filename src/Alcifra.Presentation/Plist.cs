using System.Text;
using System.Xml;
using System.Xml.Schema;
using System.Xml.Serialization;

namespace Alcifra.Presentation;

/// <summary>
/// The core's plist model for its own configuration profile (ADR 1115): a plist is built from KEY/VALUE ELEMENT PAIRS
/// (a <c>&lt;key&gt;</c> element followed by its value element), which element-per-property serialization cannot
/// express — so each fragment writes its own elements through <see cref="IXmlSerializable"/>, and the writer owns
/// every byte of escaping (ADR 1114).
/// </summary>
/// <remarks>
/// This is deliberately the core's OWN small copy of the model the provisioning repository shares between its module
/// and its console tool (their ADR 0012): the core must not consume a module repository's package, so the two models
/// are kept apart by direction and pinned by tests on both sides.
/// </remarks>
internal abstract class PlistFragment : IXmlSerializable
{
    /// <summary>plists carry no XML schema.</summary>
    public XmlSchema? GetSchema() => null;

    /// <summary>Profiles are written, never read: this model only produces documents.</summary>
    public void ReadXml(XmlReader reader) =>
        throw new NotSupportedException("Profiles are written, never read.");

    /// <summary>Writes this fragment's XML to <paramref name="writer"/>.</summary>
    public abstract void WriteXml(XmlWriter writer);
}

/// <summary>A plist VALUE: exactly one element — <c>&lt;string&gt;</c>, <c>&lt;integer&gt;</c>, and so on.</summary>
internal abstract class PlistValue : PlistFragment
{
    /// <summary>A string value, tersely (<c>("Key", "text")</c>).</summary>
    public static implicit operator PlistValue(string value) => new PlistString(value);

    /// <summary>An integer value, tersely (<c>("Key", 25)</c>).</summary>
    public static implicit operator PlistValue(long value) => new PlistInteger(value);

    /// <summary>A boolean value, tersely (<c>("Key", true)</c>).</summary>
    public static implicit operator PlistValue(bool value) => new PlistBool(value);
}

/// <summary>A plist <c>&lt;string&gt;</c> value; the serializer escapes the text.</summary>
/// <param name="Value">The text the element carries.</param>
internal sealed class PlistString(string Value) : PlistValue
{
    /// <summary>The text the element carries.</summary>
    public string Value { get; } = Value;

    /// <inheritdoc />
    public override void WriteXml(XmlWriter writer) => writer.WriteElementString("string", Value);
}

/// <summary>A plist <c>&lt;integer&gt;</c> value, written culture-independently.</summary>
/// <param name="Value">The number the element carries.</param>
internal sealed class PlistInteger(long Value) : PlistValue
{
    /// <summary>The number the element carries.</summary>
    public long Value { get; } = Value;

    /// <inheritdoc />
    public override void WriteXml(XmlWriter writer) =>
        writer.WriteElementString("integer", Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>A plist boolean value — the bare <c>&lt;true/&gt;</c> or <c>&lt;false/&gt;</c> element.</summary>
/// <param name="Value">Whether the element is <c>true</c>.</param>
internal sealed class PlistBool(bool Value) : PlistValue
{
    /// <summary>Whether the element is <c>true</c>.</summary>
    public bool Value { get; } = Value;

    /// <inheritdoc />
    public override void WriteXml(XmlWriter writer)
    {
        writer.WriteStartElement(Value ? "true" : "false");
        writer.WriteEndElement();
    }
}

/// <summary>A plist <c>&lt;data&gt;</c> value: base64 over the bytes.</summary>
/// <param name="Value">The bytes the element carries.</param>
internal sealed class PlistData(byte[] Value) : PlistValue
{
    /// <summary>The bytes the element carries.</summary>
    public byte[] Value { get; } = Value;

    /// <inheritdoc />
    public override void WriteXml(XmlWriter writer) =>
        writer.WriteElementString("data", Convert.ToBase64String(Value));
}

/// <summary>A plist <c>&lt;array&gt;</c> value: its items in order.</summary>
/// <param name="Items">The values the array carries, in order.</param>
internal sealed class PlistArray(IReadOnlyList<PlistValue> Items) : PlistValue
{
    /// <summary>The values the array carries, in order.</summary>
    public IReadOnlyList<PlistValue> Items { get; } = Items;

    /// <inheritdoc />
    public override void WriteXml(XmlWriter writer)
    {
        writer.WriteStartElement("array");
        foreach (var item in Items)
        {
            item.WriteXml(writer);
        }

        writer.WriteEndElement();
    }
}

/// <summary>A plist <c>&lt;dict&gt;</c> value: its key/value pairs in insertion order.</summary>
internal sealed class PlistDict : PlistValue
{
    private readonly List<(string Key, PlistValue Value)> _entries = [];

    /// <summary>The pairs, in insertion order.</summary>
    public IReadOnlyList<(string Key, PlistValue Value)> Entries => _entries;

    /// <summary>Appends one key/value pair.</summary>
    public PlistDict Add(string key, PlistValue value)
    {
        _entries.Add((key, value));
        return this;
    }

    /// <inheritdoc />
    public override void WriteXml(XmlWriter writer)
    {
        writer.WriteStartElement("dict");
        foreach (var (key, value) in _entries)
        {
            writer.Key(key);
            value.WriteXml(writer);
        }

        writer.WriteEndElement();
    }
}

/// <summary>
/// A plist fragment supplied as TEXT — a module's payload body (ABI 1.27): re-read through an XmlReader and copied
/// node by node, so a malformed body fails HERE (where the module can be named) instead of producing a broken
/// profile, and every byte still passes through the writer.
/// </summary>
/// <param name="Xml">The fragment's XML: plist key/value element pairs.</param>
internal sealed class PlistXmlFragment(string Xml) : PlistValue
{
    /// <summary>The fragment's XML.</summary>
    public string Xml { get; } = Xml;

    /// <inheritdoc />
    /// <exception cref="XmlException">The fragment is not well-formed XML.</exception>
    public override void WriteXml(XmlWriter writer)
    {
        using var read = XmlReader.Create(new StringReader(Xml), new XmlReaderSettings
        {
            ConformanceLevel = ConformanceLevel.Fragment,
            DtdProcessing = DtdProcessing.Prohibit,
        });
        // WriteNode COPIES an element and leaves the reader ON the node that follows it — so the loop must not Read()
        // again after a copy, or every element's following value (a plist pair's <string>, say) would be skipped.
        var positioned = read.Read();
        while (positioned)
        {
            if (read.NodeType == XmlNodeType.Element)
            {
                writer.WriteNode(read, defattr: true);
                positioned = read.NodeType is not (XmlNodeType.None or XmlNodeType.EndEntity) && !read.EOF;
                continue;
            }

            positioned = read.Read();
        }
    }
}

/// <summary>One payload of the configuration profile: its body, then the five <c>Payload*</c> keys every payload carries.</summary>
internal sealed class PayloadDict : PlistValue
{
    /// <summary>The payload's type (e.g. <c>com.apple.mail.managed</c>); emitted as <c>PayloadType</c>.</summary>
    public required string Type { get; init; }

    /// <summary>The name a person sees for this payload; emitted as <c>PayloadDisplayName</c>.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The full reverse-DNS identifier; emitted as <c>PayloadIdentifier</c>.</summary>
    public required string Identifier { get; init; }

    /// <summary>The stable UUID; emitted as <c>PayloadUUID</c>.</summary>
    public required string Uuid { get; init; }

    /// <summary>The payload's own keys, in order, written BEFORE the <c>Payload*</c> keys.</summary>
    public IReadOnlyList<(string Key, PlistValue Value)> Body { get; init; } = [];

    /// <summary>A module payload's body as a raw fragment (ABI 1.27) — written before the <c>Payload*</c> keys.</summary>
    public string? RawBody { get; init; }

    /// <inheritdoc />
    public override void WriteXml(XmlWriter writer)
    {
        writer.WriteStartElement("dict");
        if (RawBody is { } raw)
        {
            new PlistXmlFragment(raw).WriteXml(writer);
        }

        foreach (var (key, value) in Body)
        {
            writer.Key(key);
            value.WriteXml(writer);
        }

        writer.Key("PayloadDisplayName");
        new PlistString(DisplayName).WriteXml(writer);
        writer.Key("PayloadIdentifier");
        new PlistString(Identifier).WriteXml(writer);
        writer.Key("PayloadType");
        new PlistString(Type).WriteXml(writer);
        writer.Key("PayloadUUID");
        new PlistString(Uuid).WriteXml(writer);
        writer.Key("PayloadVersion");
        new PlistInteger(1).WriteXml(writer);
        writer.WriteEndElement();
    }
}

/// <summary>Serializing the profile, and the <c>&lt;key&gt;</c> element helper.</summary>
internal static class PlistXml
{
    /// <summary>
    /// Serializes one dictionary as a WHOLE plist document — the XML declaration, Apple's plist DOCTYPE and the
    /// <c>&lt;plist version="1.0"&gt;</c> wrapper. The writer declares UTF-8 (a plain <see cref="StringWriter"/>
    /// would declare UTF-16 and make the document a lie).
    /// </summary>
    public static string Document(PlistDict root)
    {
        using var text = new Utf8StringWriter();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings
        {
            Indent = false,
            ConformanceLevel = ConformanceLevel.Document,
        }))
        {
            writer.WriteStartDocument();
            writer.WriteDocType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null);
            writer.WriteStartElement("plist");
            writer.WriteAttributeString("version", "1.0");
            root.WriteXml(writer);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return text.ToString();
    }

    /// <summary>Writes the <c>&lt;key&gt;</c> element that names the value which follows it.</summary>
    public static void Key(this XmlWriter writer, string key) => writer.WriteElementString("key", key);

    /// <summary>A <see cref="StringWriter"/> that reports UTF-8, so the declaration XmlWriter emits tells the truth.</summary>
    private sealed class Utf8StringWriter : StringWriter
    {
        /// <summary>The encoding the declared XML document claims.</summary>
        public override Encoding Encoding => Encoding.UTF8;
    }
}

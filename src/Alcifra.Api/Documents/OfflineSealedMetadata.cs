using System.Text;
using System.Text.Json.Nodes;

namespace Alcifra.Api.Documents;

/// <summary>
/// Content-naming metadata of an offline export that travels in <c>tree/sealed.p7m</c> instead of in the clear
/// (#2785, ADR 1215): the full files are kept for the sealed artefact and a redacted copy is written to the zip.
/// Structural ids, dates and extensions stay plaintext; opening the sealed part through <c>SealedExport.WithOpened</c>
/// overlays the full files, so the merger and offline responder see the export unchanged.
/// </summary>
internal sealed class OfflineSealedMetadata
{
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    /// <summary>The full files to place inside the sealed part, by archive path.</summary>
    public IReadOnlyDictionary<string, string> Files => _files;

    /// <summary>Stores the full file for the sealed part and returns the redacted plaintext representation.</summary>
    public string Store(string path, string fullContent)
    {
        _files[path] = fullContent;
        return Redact(path, fullContent);
    }

    /// <summary>
    /// Stores a file only in the sealed part — no plaintext placeholder is written (write-back metadata: tags and
    /// capabilities, ADR 1230).
    /// </summary>
    public void StoreHidden(string path, string fullContent) => _files[path] = fullContent;

    /// <summary>The plaintext representation of <paramref name="fullContent"/> with the content-naming fields removed.</summary>
    internal static string Redact(string path, string fullContent) =>
        path.EndsWith(".jsonl", StringComparison.Ordinal)
            ? RedactLines(path, fullContent)
            : RedactDocument(path, fullContent);

    private static string RedactLines(string path, string fullContent)
    {
        var builder = new StringBuilder();
        foreach (var line in fullContent.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (JsonNode.Parse(line) is not JsonObject row)
            {
                continue;
            }

            switch (path)
            {
                case "tree/documents.jsonl":
                    if (row.ContainsKey("name"))
                    {
                        row["name"] = string.Empty;
                    }

                    if (row.ContainsKey("sensitivityLabel"))
                    {
                        row["sensitivityLabel"] = null;
                    }

                    break;
                case "tree/versions.jsonl":
                    if (row.ContainsKey("comment"))
                    {
                        row["comment"] = null;
                    }

                    if (row.ContainsKey("systemComment"))
                    {
                        row["systemComment"] = null;
                    }

                    break;
                case "tree/references.jsonl":
                    if (row.ContainsKey("targetName"))
                    {
                        row["targetName"] = string.Empty;
                    }

                    break;
            }

            builder.Append(row.ToJsonString()).Append('\n');
        }

        return builder.ToString();
    }

    private static string RedactDocument(string path, string fullContent)
    {
        if (JsonNode.Parse(fullContent) is not JsonNode node)
        {
            return fullContent;
        }

        switch (path)
        {
            case "labels/labels.json" when node is JsonArray labels:
                foreach (var label in labels.OfType<JsonObject>())
                {
                    if (label.ContainsKey("name"))
                    {
                        label["name"] = string.Empty;
                    }
                }

                break;
            case "masks/masks.json" when node is JsonArray masks:
                foreach (var mask in masks.OfType<JsonObject>())
                {
                    if (mask["version"] is JsonObject version && version.ContainsKey("name"))
                    {
                        version["name"] = string.Empty;
                    }

                    if (mask["fields"] is JsonArray fields)
                    {
                        foreach (var field in fields.OfType<JsonObject>())
                        {
                            if (field.ContainsKey("name"))
                            {
                                field["name"] = string.Empty;
                            }
                        }
                    }
                }

                break;
            case "principals/principals.json" when node is JsonObject principals:
                if (principals["users"] is JsonArray users)
                {
                    foreach (var user in users.OfType<JsonObject>())
                    {
                        if (user.ContainsKey("email"))
                        {
                            user["email"] = string.Empty;
                        }

                        if (user.ContainsKey("displayName"))
                        {
                            user["displayName"] = string.Empty;
                        }
                    }
                }

                break;
            case "manifest.json" when node is JsonObject manifest:
                if (manifest["root"] is JsonObject root && root.ContainsKey("name"))
                {
                    root["name"] = string.Empty;
                }

                if (manifest["roots"] is JsonArray roots)
                {
                    foreach (var anchor in roots.OfType<JsonObject>().Where(a => a.ContainsKey("name")))
                    {
                        anchor["name"] = string.Empty;
                    }
                }

                break;
        }

        return node.ToJsonString();
    }
}

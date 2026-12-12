using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

/// <summary>
/// A log template's numeric format specifier must not meet an argument that is not a number (#2763).
/// </summary>
/// <remarks>
/// <para>
/// <b>The bug this guards</b> (found on the Pixel walk of the phone's USB security key, AlcifraMobile #490): a
/// template said <c>"… endpoints {In:X2}/{Out:X2}"</c> and the arguments were Android's <c>UsbAddressing</c>
/// <b>enum</b>. The formatting runs when the call EXECUTES, and an enum refuses every numeric format except
/// <c>G/g/X/x/F/f/D/d</c> — here <c>X2</c> with a width — so the logging provider threw
/// <c>ArgumentException</c> <b>inside the logger</b>, on the caller's thread, aborting the operation that line was
/// meant to explain. It read as a USB hang for several walk rounds.
/// </para>
/// <para>
/// <b>What is checked, and what cannot be.</b> This is a source scan, not a compiler: it resolves nothing. So a
/// numeric specifier is allowed only where the argument's TEXT proves a number — a numeric literal, an explicit
/// numeric cast, or a member whose name is a numeric quantity (<c>Count</c>, <c>Length</c>, <c>…Milliseconds</c>,
/// <c>Total…</c>, …). Every other site is listed in <c>tools/log-format-specifiers.tsv</c> with its reason: an
/// argument of an external int type (<c>device.VendorId</c>) or a <c>Guid</c> with <c>D</c> is legitimate and the
/// scan cannot know it — that is what an inventory is for, and like every ratchet here it only falls. The named
/// decision for the failure mode is <b>cast at the call</b> (<c>(int)endpoint.Address</c>) — an enum then formats
/// as the number it already is.
/// </para>
/// <para>
/// <b>The inventory is under <c>tools/</c></b> like the grep-gate one (ADR 0484): its site lines name private-tool
/// files a published test may not mention, and the guard runs where the sites are.
/// </para>
/// </remarks>
public class LogFormatSpecifierRatchetTests
{
    // The logging entry points: Microsoft.Extensions.Logging's static calls, and the wrapper helpers a project adds
    // over an ILogger<T> (the desktop's DesktopLog.Debug(template, values) is one) — a wrapper formats identically.
    private static readonly Regex LogCall = new(
        @"\b(?:Log(?:Trace|Debug|Information|Warning|Error|Critical)|\w*Log\s*\.\s*(?:Trace|Debug|Information|Warning|Error|Critical|Info|Warn|Fatal))\s*\(",
        RegexOptions.Compiled);

    // EVERY placeholder, specifier or not — an earlier {Name} still consumes an argument, so filtering to the
    // numeric ones first would shift every ordinal after it onto the wrong argument. {Name,8:F0} keeps the
    // alignment (before the colon) out of the specifier.
    private static readonly Regex Placeholder = new(@"\{(?<arg>[^:{}]+?)(?:\s*:\s*(?<spec>[^}]+))?\}", RegexOptions.Compiled);

    // The specifiers only a NUMBER (or a Guid/time span, where noted) accepts. A plain {Name} has none and is fine.
    private static readonly Regex NumericSpecifier = new(@"^[XxBbNnFfDdGg]\d*$", RegexOptions.Compiled);

    // What proves a number without a compiler: a numeric cast, a numeric literal, or a quantity by name.
    private static readonly Regex NumericEvidence = new(
        @"\(\s*(?:u?int|u?long|u?short|u?byte|sbyte|double|float|decimal)\s*\)"          // (int)x
        + @"|^\s*-?\d[\d_]*(?:\.\d+)?[fFdDmM]?\s*$"                                        // 42, 3.5f
        + @"|\b(?:Count|Length)\b"                                                         // x.Count, s.Length
        + @"|\b(?:Total|Elapsed|Remaining)\w*\b"                                           // TotalMilliseconds
        + @"|\b\w+(?:Milliseconds|Seconds|Minutes|Hours|Days|Ticks|Bytes|Kb|Mb|Gb)\b"      // timeoutMs, sizeBytes
        + @"|\b\w*(?:Count|Length|Size|Id|Height|Width|Extent)\b",                           // documentCount, viewport.Height
        RegexOptions.Compiled);

    [Fact]
    public void A_numeric_specifier_meets_only_an_argument_that_proves_a_number()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root || !PrivateRepositoryGate.IsPrivateRepository(root))
        {
            return;
        }

        var inventory = Inventory(root);
        var sites = ObservedSites(root);

        var added = sites.Keys.Where(site => !inventory.ContainsKey(site))
            .Select(site => $"{site.Path}: {sites[site]}\t\t# <why this is numeric — or cast at the call>")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(added.Count == 0,
            "A log template gives a numeric format specifier to an argument that does not prove a number (#2763). "
            + "An ENUM there makes the logging provider throw inside the logger and aborts the caller. Cast at the "
            + "call — (int)endpoint.Address — or record the site with its reason in tools/log-format-specifiers.tsv:"
            + Environment.NewLine + string.Join(Environment.NewLine, added));

        var stale = inventory.Keys.Where(site => !sites.ContainsKey(site)).Select(site => site.Path).Order(StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0,
            "These listed log-format sites are gone. The list only falls — remove their rows from "
            + "tools/log-format-specifiers.tsv in the same change:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    /// <summary>The planted case: the exact shape that cost the walk must fail the scanner.</summary>
    [Fact]
    public void The_enum_in_a_template_is_caught()
    {
        var flagged = SitesIn("""
            Log.LogInformation("Security key: opened (endpoints {In:X2}/{Out:X2})", device.VendorId, incoming.Address, outgoing.Address);
            Log.LogInformation("Filed {Count:N0} documents in {Elapsed:F1} ms", documents.Count, stopwatch.Elapsed.TotalMilliseconds);
            Log.LogInformation("Planted document {DocumentId}", documentId);
            """).ToList();

        var site = Assert.Single(flagged);
        Assert.Contains("{In:X2}", site.Detail);
    }

    private readonly record struct Site(string Path, string Hash);

    private static Dictionary<Site, string> Inventory(string root)
    {
        var path = Path.Combine(root, "tools", "log-format-specifiers.tsv");
        Assert.True(File.Exists(path), "tools/log-format-specifiers.tsv is missing: it is the inventory this ratchet maintains (#2763).");
        var inventory = new Dictionary<Site, string>();
        foreach (var line in File.ReadLines(path).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var parts = line.Split('\t', 4);
            inventory[new Site(parts[1], parts[0])] = parts[2];
        }

        return inventory;
    }

    private static Dictionary<Site, string> ObservedSites(string root)
    {
        var sites = new Dictionary<Site, string>();
        var files = new[] { "src", "tools" }
            .SelectMany(dir => Directory.Exists(Path.Combine(root, dir))
                ? Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs", SearchOption.AllDirectories)
                : []);
        foreach (var file in files)
        {
            var segments = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Contains("obj") || segments.Contains("bin") || segments.Contains("Migrations") || segments.Contains("node_modules"))
            {
                continue;
            }

            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (var (line, detail) in SitesIn(File.ReadAllText(file)))
            {
                var hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(line)));
                sites.TryAdd(new Site(relative, hash), detail);
            }
        }

        return sites;
    }

    // Every numeric-specifier call site in a source text: the call with a literal template whose i-th placeholder
    // carries a numeric specifier and the i-th argument does not prove a number.
    private static IEnumerable<(string Line, string Detail)> SitesIn(string source)
    {
        foreach (Match call in LogCall.Matches(source))
        {
            var open = call.Index + call.Length - 1;
            var arguments = SplitArguments(source, open);
            if (arguments.Count == 0)
            {
                continue;
            }

            // The template is the first literal argument — argument 0 for the static calls, argument 1 for the
            // exception-first helpers (LogWarning(e, "…"), DesktopLog.Warn(e, "…")).
            var templateIndex = -1;
            var template = (string?)null;
            for (var i = 0; i < Math.Min(2, arguments.Count); i++)
            {
                if (StringLiteral(arguments[i]) is { } literal)
                {
                    templateIndex = i;
                    template = literal;
                    break;
                }
            }

            if (template is null)
            {
                continue;
            }

            var interpolated = arguments[templateIndex].TrimStart().StartsWith('$');
            // The FULL placeholder list with its ordinals: an earlier {Name} without a specifier still consumes an
            // argument, so the numeric ones must be answered by THEIR position, not by their lugar in a filtered list.
            var placeholders = Placeholder.Matches(template).ToList();
            for (var i = 0; i < placeholders.Count; i++)
            {
                if (!placeholders[i].Groups["spec"].Success
                    || !NumericSpecifier.IsMatch(placeholders[i].Groups["spec"].Value.Trim()))
                {
                    continue;
                }

                var argument = interpolated
                    ? placeholders[i].Groups["arg"].Value
                    : templateIndex + 1 + i < arguments.Count ? arguments[templateIndex + 1 + i] : null;
                if (argument is null)
                {
                    continue; // count mismatch: the logging provider's own complaint, not this guard's
                }

                if (!NumericEvidence.IsMatch(argument))
                {
                    yield return (OneLine(source, call.Index),
                        $"{OneLine(source, call.Index)} -> {{{placeholders[i].Groups["arg"].Value.Trim()}:{placeholders[i].Groups["spec"].Value.Trim()}}} meets `{argument.Trim()}`");
                    break;
                }
            }
        }
    }

    // The literal's text, or null for a non-literal first argument (concatenation, a constant): unresolvable here.
    private static string? StringLiteral(string argument)
    {
        var text = argument.Trim();
        var start = text.StartsWith('$') ? 1 : 0;
        if (text.Length < start + 2 || text[start] != '"')
        {
            return null;
        }

        return text[start..];
    }

    // The call's arguments, split at top-level commas, respecting strings, characters and nesting.
    private static List<string> SplitArguments(string source, int openParen)
    {
        var arguments = new List<string>();
        var depth = 0;
        var current = new StringBuilder();
        var inString = false;
        var inChar = false;
        for (var i = openParen + 1; i < source.Length; i++)
        {
            var c = source[i];
            if (inString)
            {
                current.Append(c);
                if (c == '\\' && i + 1 < source.Length)
                {
                    current.Append(source[++i]);
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (inChar)
            {
                current.Append(c);
                if (c == '\'')
                {
                    inChar = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    current.Append(c);
                    break;
                case '\'':
                    inChar = true;
                    current.Append(c);
                    break;
                case '(' or '[' or '{':
                    depth++;
                    current.Append(c);
                    break;
                case ')' or ']' or '}':
                    if (depth == 0 && c == ')')
                    {
                        if (current.ToString().Trim() is { Length: > 0 } last)
                        {
                            arguments.Add(last);
                        }

                        return arguments;
                    }

                    depth--;
                    current.Append(c);
                    break;
                case ',' when depth == 0:
                    arguments.Add(current.ToString().Trim());
                    current.Clear();
                    break;
                default:
                    current.Append(c);
                    break;
            }
        }

        return arguments;
    }

    private static string OneLine(string source, int index)
    {
        var start = source.LastIndexOf('\n', index) + 1;
        var end = source.IndexOf('\n', index);
        return source[start..(end < 0 ? source.Length : end)].Trim();
    }
}

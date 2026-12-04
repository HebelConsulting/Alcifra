using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The standing principle "a gate reads a command's EXIT STATUS, never the wording it prints" (ADR 1130, issue #2592),
// as a ratchet: every remaining shell/YAML line in this repository whose gate greps a command's output is listed in
// tools/grep-gates.tsv with its decision. A NEW site fails the build until it is classified there; a converted site's
// row is removed in the same change — the list only falls, like every ratchet in this repository.
//
// WHAT IT COUNTS. Every non-comment line of every .sh script under scripts/ and tools/, and of every workflow under
// .github/workflows/, that mentions grep. That includes legitimately kept sites — a documented structured-value parse,
// a content assertion, a listing filter, a file's own content — and each says why in the inventory.
//
// WHY THE INVENTORY IS UNDER tools/. tools/ is withheld from the public mirror, and the site lines name kiosk, AWS and
// vendor scripts a published file may not mention (the same arrangement as tools/console-output-ratchet.tsv), so this
// guard runs where the gates are: the private repository and the white-label editions.
public class GrepGateRatchetTests
{
    private static readonly Regex Grep = new(@"\bgrep\b", RegexOptions.Compiled);

    [Fact]
    public void No_new_gate_greps_a_command_output()
    {
        if (RepositoryRootOrNull() is not { } root)
        {
            return;
        }

        var inventory = Inventory(root);
        var observed = ObservedSites(root);

        var added = observed.Keys
            .Where(site => !inventory.ContainsKey(site))
            .Select(site => $"{site.Path}: {observed[site]}")
            .ToList();

        Assert.True(added.Count == 0,
            "A gate greps a command's output (#2592, ADR 1130). Read the command's EXIT STATUS instead "
            + "(`if cmd; then …`), or keep the grep only as a documented structured-value parse, a content assertion, "
            + "a filter or a file-content check, and record it with its reason in tools/grep-gates.tsv:\n  "
            + string.Join("\n  ", added));
    }

    [Fact]
    public void A_listed_gate_that_converted_leaves_the_list()
    {
        if (RepositoryRootOrNull() is not { } root)
        {
            return;
        }

        var inventory = Inventory(root);
        var observed = ObservedSites(root);

        var stale = inventory
            .Where(row => !observed.ContainsKey(row.Key))
            .Select(row => $"{row.Key.Path}: {row.Value}")
            .ToList();

        Assert.True(stale.Count == 0,
            "These listed output-grep sites are gone. The list only falls — remove their rows from tools/grep-gates.tsv "
            + "in the same change:\n  " + string.Join("\n  ", stale));
    }

    /// <summary>The repository root, or null where the inventory is withheld (the public mirror).</summary>
    private static string? RepositoryRootOrNull() =>
        PrivateRepositoryGate.RepoRoot() is { } root && PrivateRepositoryGate.IsPrivateRepository(root) ? root : null;

    private readonly record struct Site(string Path, string Hash);

    /// <summary>The inventory: hash&lt;TAB&gt;path&lt;TAB&gt;decision&lt;TAB&gt;text, comments with #.</summary>
    private static Dictionary<Site, string> Inventory(string root)
    {
        var path = Path.Combine(root, "tools", "grep-gates.tsv");
        Assert.True(File.Exists(path),
            "tools/grep-gates.tsv is missing: it is the inventory this ratchet maintains (#2592, ADR 1130).");

        var inventory = new Dictionary<Site, string>();
        foreach (var line in File.ReadLines(path).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var parts = line.Split('\t', 4);
            inventory[new Site(parts[1], parts[0])] = parts.Length > 3 ? $"{parts[2]} — {parts[3]}" : parts[2];
        }

        return inventory;
    }

    /// <summary>Every non-comment line, in this repository's shell scripts and workflows, that greps.</summary>
    private static Dictionary<Site, string> ObservedSites(string root)
    {
        var sites = new Dictionary<Site, string>();
        foreach (var file in ScannedFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (var line in File.ReadLines(file))
            {
                var text = line.Trim();
                if (text.Length == 0 || text[0] == '#' || !Grep.IsMatch(text))
                {
                    continue;
                }

                var hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text)));
                sites.TryAdd(new Site(relative, hash), text);
            }
        }

        return sites;
    }

    private static IEnumerable<string> ScannedFiles(string root)
    {
        foreach (var dir in new[] { "scripts", "tools" })
        {
            var baseDir = Path.Combine(root, dir);
            if (!Directory.Exists(baseDir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(baseDir, "*.sh", SearchOption.AllDirectories))
            {
                var segments = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!segments.Contains("bin") && !segments.Contains("obj") && !segments.Contains("out")
                    && !segments.Contains("node_modules"))
                {
                    yield return file;
                }
            }
        }

        var workflows = Path.Combine(root, ".github", "workflows");
        if (Directory.Exists(workflows))
        {
            foreach (var file in Directory.EnumerateFiles(workflows)
                .Where(f => f.EndsWith(".yml", StringComparison.Ordinal) || f.EndsWith(".yaml", StringComparison.Ordinal)))
            {
                yield return file;
            }
        }
    }
}

using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The strict content-security policy refuses inline event-handler attributes (ADR 0715): an onclick/onload/...
// is dead in the browser and logs a violation on every page load (#2948). Scan every served markup file so a new
// one is caught here instead of in the next browser trail.
public class InlineEventHandlersTests
{
    private static readonly Regex Tag = new(@"<[a-zA-Z][^>]*>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HandlerAttribute = new(@"\son[a-z]+\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [Fact]
    public void Served_pages_do_not_carry_inline_event_handler_attributes()
    {
        var root = RepoPaths.Root();
        var scanned = 0;
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".cshtml" or ".html"))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal)
                || relative.Contains("/wwwroot/lib/", StringComparison.Ordinal)
                || relative.Contains("/node_modules/", StringComparison.Ordinal))
            {
                continue;
            }

            scanned++;
            var text = File.ReadAllText(file);
            // Strip comments: a documented example is not markup.
            var markup = Regex.Replace(text, @"<!--.*?-->|@\*.*?\*@", string.Empty, RegexOptions.Singleline);
            if (Tag.Matches(markup).Any(tag => HandlerAttribute.IsMatch(tag.Value)))
            {
                offenders.Add(relative);
            }
        }

        Assert.True(scanned >= 2, $"found only {scanned} markup files — the scan is broken, not the tree");
        Assert.True(offenders.Count == 0,
            "Inline event-handler attributes are blocked by the content security policy (ADR 0715); use an external "
            + "script or a nonce'd script instead (#2948):\n  " + string.Join("\n  ", offenders));
    }
}

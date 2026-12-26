using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The localization ratchet for the desktop client (#2012, ADR 1266): user-visible literals in its view models belong in
// Alcifra.Localization (all four languages), not in the code.
//
// WHAT IT COUNTS. String literals on lines that put text in front of a person: Status / MaskLine / EmptyMessage / Title
// assignments, Report / ReportError / InformAsync / ConfirmAsync / Preview.Reset calls — excluding comments, log lines,
// throws and lines that format a resource lookup. The counts below are the debt at adoption; they only fall. Convert a
// line through Strings.Get (with its resx keys in EN/DE/IT/ES), lower its file's number, and delete an entry at zero.
// A count that went UP is a new hard-coded user-visible string.
public class DesktopUserVisibleLiteralRatchetTests
{
    private static readonly Dictionary<string, int> Remaining = new()
    {
        ["src/Alcifra.DesktopClient/ViewModels/CheckoutTabViewModel.cs"] = 8,
        ["src/Alcifra.DesktopClient/ViewModels/IntrayTabViewModel.cs"] = 3,
        ["src/Alcifra.DesktopClient/ViewModels/MainWindowViewModel.DetailEdit.cs"] = 3,
        ["src/Alcifra.DesktopClient/ViewModels/MainWindowViewModel.DetailFields.cs"] = 4,
        ["src/Alcifra.DesktopClient/ViewModels/MainWindowViewModel.ItemActions.cs"] = 2,
        ["src/Alcifra.DesktopClient/ViewModels/MainWindowViewModel.Principals.cs"] = 4,
        ["src/Alcifra.DesktopClient/ViewModels/MainWindowViewModel.Screenshots.cs"] = 3,
        ["src/Alcifra.DesktopClient/ViewModels/MainWindowViewModel.ShellContext.cs"] = 1,
        ["src/Alcifra.DesktopClient/ViewModels/MainWindowViewModel.TenantSettings.cs"] = 2,
        ["src/Alcifra.DesktopClient/ViewModels/MainWindowViewModel.cs"] = 4,
        ["src/Alcifra.DesktopClient/ViewModels/NotificationRowViewModel.cs"] = 1,
        ["src/Alcifra.DesktopClient/ViewModels/PreviewViewModel.Annotations.cs"] = 3,
        ["src/Alcifra.DesktopClient/ViewModels/PreviewViewModel.cs"] = 2,
        ["src/Alcifra.DesktopClient/ViewModels/RecycleBinTabViewModel.cs"] = 7,
        ["src/Alcifra.DesktopClient/ViewModels/SearchTabViewModel.cs"] = 3,
    };

    private static readonly Regex UiSurface = new(
        @"\b(?:Status|MaskLine|EmptyMessage|Title)\s*=(?![=>])"
        + @"|\b(?:Report|ReportError|InformAsync|ConfirmAsync|Preview\.Reset)\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex NotUserFacing = new(
        @"DesktopLog\.|\bLog(?:Debug|Information|Warning|Error|Fatal|Trace)?\s*\(|\bthrow\b",
        RegexOptions.Compiled);

    private static readonly Regex ResourceLookup = new(@"(?:Strings|ViewText)\.Get\s*\(", RegexOptions.Compiled);
    private static readonly Regex Literal = new("\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Compiled);
    private static readonly Regex Letters = new(@"[A-Za-z]{2,}", RegexOptions.Compiled);

    [Fact]
    public void No_view_model_adds_a_hard_coded_user_visible_literal()
    {
        var root = RepoPaths.Root();
        var counts = Count(root);
        var grew = counts
            .Where(c => c.Value > Remaining.GetValueOrDefault(c.Key))
            .Select(c => $"  {c.Key}: {c.Value} (allowed {Remaining.GetValueOrDefault(c.Key)})")
            .ToList();

        Assert.True(grew.Count == 0,
            "User-visible literals grew in the desktop view models (#2012, ADR 1266). Put the text in Alcifra.Localization "
            + "(EN/DE/IT/ES) and render it through Strings.Get:\n" + string.Join("\n", grew));
    }

    [Fact]
    public void A_view_model_that_paid_its_debt_lowers_its_number()
    {
        var root = RepoPaths.Root();
        var counts = Count(root);
        var stale = Remaining
            .Where(r => counts.GetValueOrDefault(r.Key) < r.Value)
            .Select(r => $"  {r.Key}: allowed {r.Value}, now {counts.GetValueOrDefault(r.Key)}")
            .ToList();

        Assert.True(stale.Count == 0,
            "These view models have fewer user-visible literals than their allowance. Lower the number (or delete the "
            + "entry at zero) in the same change, so the debt cannot quietly grow back:\n" + string.Join("\n", stale));
    }

    private static Dictionary<string, int> Count(string root)
    {
        var dir = Path.Combine(root, "src", "Alcifra.DesktopClient", "ViewModels");
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var n = File.ReadLines(file).Sum(line =>
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) || !UiSurface.IsMatch(line)
                    || NotUserFacing.IsMatch(line) || ResourceLookup.IsMatch(line))
                {
                    return 0;
                }

                return Literal.Matches(line).Count(match =>
                    match.Groups[1].Value.Length >= 3 && Letters.IsMatch(match.Groups[1].Value));
            });
            if (n > 0)
            {
                counts[Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/')] = n;
            }
        }

        return counts;
    }
}

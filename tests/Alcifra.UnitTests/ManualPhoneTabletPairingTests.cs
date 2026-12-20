using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The standing principle (ADR 1224, #2927): a phone or tablet screenshot is never shown alone — both form factors
// appear side by side. In the core manual the responsive web tiers are the phone/tablet screenshots, and every one
// of them must be a #phone-tablet pair (phone + tablet), never a #shot of one alone. The website gets the same
// files through the site bundle and renders every file of a figure side by side.
public partial class ManualPhoneTabletPairingTests
{
    [Theory]
    [InlineData("manual/manual.typ")]
    [InlineData("manual/manual.de.typ")]
    public void No_phone_or_tablet_screenshot_is_shown_alone(string manual)
    {
        var source = File.ReadAllText(Path.Combine(RepoPaths.Root(), manual));

        // A phone/tablet tier screenshot rendered by #shot or #pair without its counterpart is the defect — and it is
        // the literal path shape the manual uses for the responsive screenshots, so prose cannot satisfy it.
        var lone = LonePhoneTabletShot().Matches(source).Select(m => m.Value).ToList();
        Assert.True(lone.Count == 0,
            $"{manual} shows a responsive phone or tablet screenshot alone:\n  " + string.Join("\n  ", lone)
            + "\n\nUse #phone-tablet(phone, tablet, caption) so the phone and the tablet appear side by side (ADR 1224).");
    }

    [Theory]
    [InlineData("manual/manual.typ")]
    [InlineData("manual/manual.de.typ")]
    public void Every_phone_tablet_pair_holds_one_phone_and_one_tablet(string manual)
    {
        var source = File.ReadAllText(Path.Combine(RepoPaths.Root(), manual));
        var pairs = PhoneTablet().Matches(source)
            .Select(m => (Phone: m.Groups["phone"].Value, Tablet: m.Groups["tablet"].Value))
            .ToList();

        // Anti-vacuous: the chapter has three pairs today, and a parse that stopped seeing them must fail.
        Assert.True(pairs.Count >= 3, $"{manual} yielded {pairs.Count} #phone-tablet pairs; the parser or the chapter moved.");

        var wrong = pairs
            .Where(p => !p.Phone.Contains("web-phone-", StringComparison.Ordinal)
                     || !p.Tablet.Contains("web-tablet-", StringComparison.Ordinal))
            .Select(p => $"{p.Phone} + {p.Tablet}")
            .ToList();
        Assert.Empty(wrong);
    }

    [GeneratedRegex(@"#(?:shot|pair)\(\s*""screenshots/(?:de/)?web-(?:phone|tablet)-[^""]+""")]
    private static partial Regex LonePhoneTabletShot();

    [GeneratedRegex(@"#phone-tablet\(""(?<phone>[^""]+)"",\s*""(?<tablet>[^""]+)""")]
    private static partial Regex PhoneTablet();
}

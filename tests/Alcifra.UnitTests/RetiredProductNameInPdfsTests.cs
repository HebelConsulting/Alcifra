using UglyToad.PdfPig;

namespace Alcifra.UnitTests;

// #2514, owner's observation 2026-11-30: the brand rename (ADR 1018) covered prose, its sources and its Typst
// sources — but a generated artefact is BINARY, and a stale committed build kept shipping the retired name into
// the product's own downloads: the porter manual (title, tool path, footer — its .typ was already renamed), 13
// demo sample documents ("Fiktives Demo-Dokument von …" in the middle of the product demonstration), the
// patch-code batch (composed from those samples), and one stale line in each user manual. The sources are
// renamed now; this guard keeps the NEXT stale build from shipping silently: EVERY committed PDF is scanned,
// and the only exemptions are the functional identifiers below, each with the reason it stays.
public sealed class RetiredProductNameInPdfsTests
{
    private const string RetiredName = "simplarchive";

    // The brand rule exempts functional identifiers (ADR 0610): a name a machine matches on IS the thing it
    // names. These are still in use; each line carrying one is exempt, and the list is the debt — renaming what
    // it names retires the entry.
    private static readonly string[] AllowedIdentifiers =
    [
        // docs/deploy/create-tenant.sh still reads this environment variable, and the installation manual
        // documents that script verbatim.
        "SIMPLARCHIVE_URL",
        // The vendor feed's package ids of the FIRST vendor setup (2026-10-07/08): the manual's commands are the
        // ones that were actually run, so they carry the ids of that day. Renaming the feed is its own project.
        "simplarchive.licensing",
        "simplarchive.moduleabi",
    ];

    // Every committed PDF that reaches a reader or the demo: the downloadables, the demo documents the seeders
    // file, the browsable samples, and (privately) the deploy and porter manuals. A directory a checkout does
    // not have — the public mirror withholds docs/ (ADR 0484) — is simply not scanned here; its private
    // counterpart runs this test too.
    private static readonly string[] ScannedDirectories =
    [
        "src/Alcifra.Api/wwwroot/download",
        "src/Alcifra.Api/DemoData",
        "samples",
        "docs",
    ];

    [Fact]
    public void No_committed_pdf_carries_the_retired_product_name()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return; // a source export without the repository: nothing of ours to scan
        }

        var offenders = new List<string>();
        var scanned = 0;
        foreach (var directory in ScannedDirectories)
        {
            var path = Path.Combine(root, directory);
            if (!Directory.Exists(path))
            {
                continue;
            }

            foreach (var pdf in Directory.EnumerateFiles(path, "*.pdf", SearchOption.AllDirectories))
            {
                scanned++;
                offenders.AddRange(Offences(Path.GetRelativePath(root, pdf), pdf));
            }
        }

        Assert.True(
            scanned > 0,
            "No PDF was scanned — the directories have moved, so this guard is checking nothing (which is how a "
            + "stale build ships silently). Update ScannedDirectories with them.");
        Assert.True(
            offenders.Count == 0,
            "A committed PDF carries the retired product name (ADR 1018). A generated artefact was not rebuilt "
            + "after a source was renamed — rebuild it (its source's header says how), or, where the name is a "
            + "functional identifier still in use, add it to AllowedIdentifiers WITH its reason:\n  "
            + string.Join("\n  ", offenders));
    }

    private static IEnumerable<string> Offences(string relativePath, string pdfPath)
    {
        using var document = PdfDocument.Open(pdfPath);
        foreach (var page in document.GetPages())
        {
            // Line-wise, so an exempted identifier excuses only its own line — the manual documents a script
            // that reads SIMPLARCHIVE_URL, which must not whitelist the rest of the page.
            foreach (var line in page.Text.Split('\n'))
            {
                if (!line.Contains(RetiredName, StringComparison.OrdinalIgnoreCase)
                    || AllowedIdentifiers.Any(allowed => line.Contains(allowed, StringComparison.Ordinal)))
                {
                    continue;
                }

                yield return $"{relativePath} page {page.Number}: {line.Trim()}";
            }
        }
    }
}

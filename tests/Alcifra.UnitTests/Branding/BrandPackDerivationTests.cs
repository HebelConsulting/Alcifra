using System.Diagnostics;
using System.Text.Json;
using Alcifra.Infrastructure.Branding;
using Json.Schema;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Alcifra.UnitTests.Branding;

// The kiosk's runtime packs are the PROJECTION of their brand sources (ADR 1124), never written by hand:
// tools/brands/<slug>/brand.json (+assets/) generates tools/kiosk/brand-packs/<slug>/. Three things are held here:
// regenerating changes nothing; every pack loads through the REAL store (its palettes pass the server's own rules);
// and every source validates against the build or runtime schema. Gated: the inputs live under tools/, which the
// public mirror withholds (ADR 0484), so the guards stand down there and only there.
public sealed class BrandPackDerivationTests
{
    private static string? PrivateRoot =>
        PrivateRepositoryGate.RepoRoot() is { } root && PrivateRepositoryGate.IsPrivateRepository(root) ? root : null;

    [Fact]
    public void Every_committed_pack_is_the_projection_of_its_brand_source()
    {
        if (PrivateRoot is not { } root)
        {
            return;
        }

        var start = new ProcessStartInfo("python3")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(Path.Combine(root, "scripts", "generate-brand-packs.py"));
        start.ArgumentList.Add("--check");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stdout + stderr);
    }

    [Fact]
    public void Every_committed_pack_loads_through_the_store()
    {
        if (PrivateRoot is not { } root)
        {
            return;
        }

        var directory = Path.Combine(root, "tools", "kiosk", "brand-packs");
        var expected = Directory.EnumerateDirectories(directory)
            .Where(d => File.Exists(Path.Combine(d, "pack.json")))
            .Select(d => Path.GetFileName(d)!)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(expected.Count >= 5, $"found only {expected.Count} packs under tools/kiosk/brand-packs");

        var store = new DirectoryBrandPackStore(
            Options.Create(new BrandPacksOptions { Directory = directory }),
            NullLogger<DirectoryBrandPackStore>.Instance);

        // A pack the store left out (a broken palette, a missing key) simply would not be listed — so the listing IS
        // the verdict that every pack loaded.
        Assert.Equal(expected, store.AvailablePackIds.Order(StringComparer.Ordinal).ToList());
        foreach (var id in expected)
        {
            var pack = store.Find(id);
            Assert.NotNull(pack);
            Assert.False(string.IsNullOrWhiteSpace(pack!.ProductName));
            Assert.NotEmpty(pack.Version);
            Assert.NotNull(store.Open(id, "wordmarkLight"));
            Assert.NotNull(store.Open(id, "wordmarkDark"));
            Assert.NotNull(store.Open(id, "favicon"));
        }
    }

    // ADR 1105, made structural: a pack's wordmark is the brand's MARK — never a lockup that spells the name. A
    // <text> element is the one spelling we can see mechanically; the SVG rules are the build wordmark's own
    // (BrandWordmarkTests), so one rule governs every SVG the product may draw.
    [Fact]
    public void Every_declared_pack_svg_is_a_self_contained_mark()
    {
        if (PrivateRoot is not { } root)
        {
            return;
        }

        var packs = Path.Combine(root, "tools", "kiosk", "brand-packs");
        var checkedAny = false;
        foreach (var directory in Directory.EnumerateDirectories(packs))
        {
            var manifest = Path.Combine(directory, "pack.json");
            if (!File.Exists(manifest))
            {
                continue;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            if (!document.RootElement.TryGetProperty("assets", out var assets))
            {
                continue;
            }

            foreach (var asset in assets.EnumerateObject())
            {
                var file = Path.Combine(directory, asset.Value.GetString()!);
                if (!file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                checkedAny = true;
                var svg = System.Xml.Linq.XDocument.Load(file).Root!;
                var elements = svg.DescendantsAndSelf().Select(e => e.Name.LocalName).ToHashSet();
                foreach (var forbidden in new[] { "text", "script", "image", "foreignObject", "style" })
                {
                    Assert.False(elements.Contains(forbidden),
                        $"{Path.GetFileName(directory)}/{Path.GetFileName(file)} contains <{forbidden}>; a pack's wordmark must be the brand's MARK, never a lockup that spells a name (ADR 1105).");
                }
            }
        }

        Assert.True(checkedAny, "no declared pack SVG was checked");
    }

    [Fact]
    public void Every_brand_source_validates_against_the_schema_its_kind_requires()
    {
        if (PrivateRoot is not { } root)
        {
            return;
        }

        // The runtime schema references the build schema's $defs by $id, so both register in the (process-wide)
        // registry EvaluationOptions consults for external refs.
        var build = JsonSchema.FromText(File.ReadAllText(Path.Combine(root, "brand", "brand.schema.json")));
        var runtime = JsonSchema.FromText(File.ReadAllText(Path.Combine(root, "brand", "brand-runtime.schema.json")));
        SchemaRegistry.Global.Register(build);
        SchemaRegistry.Global.Register(runtime);
        var options = new EvaluationOptions { OutputFormat = OutputFormat.List };

        var sources = Directory.EnumerateDirectories(Path.Combine(root, "tools", "brands"))
            .Where(d => File.Exists(Path.Combine(d, "brand.json")))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(sources.Count >= 5, $"found only {sources.Count} brand sources under tools/brands");

        var builds = 0;
        var runtimeOnly = 0;
        foreach (var source in sources)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(source, "brand.json")));
            var isBuild = document.RootElement.TryGetProperty("fileStem", out _);
            if (isBuild)
            {
                builds++;
            }
            else
            {
                runtimeOnly++;
            }

            var schema = isBuild ? build : runtime;
            var evaluation = schema.Evaluate(document.RootElement, options);
            Assert.True(evaluation.IsValid,
                $"{Path.GetRelativePath(root, Path.Combine(source, "brand.json"))} violates its schema:\n{evaluation}");
        }

        // Anti-vacuity: the corpus must exercise both kinds, or a schema that matched nothing would pass.
        Assert.True(builds >= 2, $"only {builds} build brands");
        Assert.True(runtimeOnly >= 3, $"only {runtimeOnly} runtime-only brands");
    }
}

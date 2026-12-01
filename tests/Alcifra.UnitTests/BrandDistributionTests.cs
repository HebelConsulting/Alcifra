using System.Text.RegularExpressions;
using Alcifra.Theming;

namespace Alcifra.UnitTests;

// What a build produces is named by the brand (ADR 0994): the scripts and workflows read it through scripts/brand.sh,
// and nothing on the build path spells a package or image name by hand, or a white-label build would ship ours.
public partial class BrandDistributionTests
{
    // A package, image or manual name written out: "Alcifra-$version-…", "Alcifra-*.dmg",
    // "Alcifra-Manual.pdf", "ghcr.io/hebelconsulting/…".
    [GeneratedRegex(@"(Alcifra|Alcifra)-(\$|\*|\{|Manual)|ghcr\.io/hebelconsulting/")]
    private static partial Regex HandWrittenName();

    [GeneratedRegex(@"ghcr\.io/hebelconsulting/alcifra-base-[a-z]+@sha256:[0-9a-f]{64}")]
    private static partial Regex BaseImage();

    // The build path: the files that produce and publish packages, images and the chart.
    public static TheoryData<string> BuildPath() =>
    [
        "scripts/package-macos-dmg.sh",
        "scripts/package-windows-linux.sh",
        "scripts/package-clients.sh",
        "scripts/package-chart.sh",
        "Dockerfile",
        ".github/workflows/desktop-packages.yml",
        ".github/workflows/docker-publish.yml",
        ".github/workflows/manual.yml",
        "scripts/generate-manual.sh",
        "scripts/edition-manual.sh",
    ];

    [Theory]
    [MemberData(nameof(BuildPath))]
    public void The_build_path_takes_names_from_the_brand(string relative)
    {
        var path = Path.Combine(RepoPaths.Root(), relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"{relative} is listed as a build-path file but does not exist.");

        var offenders = File.ReadAllLines(path)
            .Select((line, index) => (line, number: index + 1))
            .Where(l => !l.line.TrimStart().StartsWith('#') && HandWrittenName().IsMatch(l.line))
            // package-chart.sh names the chart's own defaults once, to replace them.
            .Where(l => !l.line.Contains("shipped_images=", StringComparison.Ordinal))
            // Our base images (ADR 1088) are shared infrastructure every edition builds on, never a deliverable a brand
            // names: pinned by digest, the same for every brand.
            .Where(l => !BaseImage().IsMatch(l.line))
            .Select(l => $"{relative}:{l.number}: {l.line.Trim()}")
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Names written by hand where the brand should name them (source scripts/brand.sh):\n{string.Join("\n", offenders)}");
    }

    [Fact]
    public void The_distribution_identifiers_are_complete()
    {
        var distribution = Brand.Shipped.Distribution;
        Assert.Matches(@"^[a-z0-9]+(\.[a-z0-9-]+)+$", distribution.BundleId);
        Assert.Contains('/', distribution.ReleaseRepository);
        Assert.False(string.IsNullOrWhiteSpace(distribution.ImageRegistry));
        Assert.False(string.IsNullOrWhiteSpace(distribution.ImageName));
        Assert.False(string.IsNullOrWhiteSpace(distribution.ChartName));
        Assert.False(string.IsNullOrWhiteSpace(distribution.Domains.Demo));
    }

    // A customer pulls from where the chart says (ADR 1060), which may not be where the images were pushed. A chart naming
    // the place they were built would ask a customer's cluster for a registry it has no credential for.
    [Fact]
    public void The_chart_names_where_a_customer_pulls_and_that_defaults_to_where_images_are_pushed()
    {
        var root = RepoPaths.Root();
        Assert.Contains("$BRAND_DELIVERY_REGISTRY/$image_name", File.ReadAllText(Path.Combine(root, "scripts", "package-chart.sh")), StringComparison.Ordinal);
        Assert.Contains("distribution.get(\"deliveryRegistry\") or distribution[\"imageRegistry\"]", File.ReadAllText(Path.Combine(root, "scripts", "brand.sh")), StringComparison.Ordinal);
        Assert.Contains("\"deliveryRegistry\"", File.ReadAllText(Path.Combine(root, "brand", "brand.schema.json")), StringComparison.Ordinal);
    }

    // Every template running one of our own images asks for it with the pull secret (ADR 1060). The MTA and the OCR sidecar
    // did not, and a registry needing a credential would have left their pods unable to start.
    [Fact]
    public void Every_template_running_our_own_image_carries_the_pull_secrets()
    {
        var templates = Path.Combine(RepoPaths.Root(), "charts", "alcifra", "templates");
        var ours = new[] { "include \"alcifra.image\"", ".Values.postfix.image.repository", ".Values.deps.ocr.image" };
        var running = Directory.GetFiles(templates, "*.yaml", SearchOption.AllDirectories)
            .Where(f => ours.Any(File.ReadAllText(f).Contains)).ToList();

        Assert.True(running.Count >= 3, $"The scan found only: {string.Join(", ", running)}");
        Assert.All(running, f => Assert.Contains(".Values.imagePullSecrets", File.ReadAllText(f), StringComparison.Ordinal));
    }

    // Who publishes is the brand's to say (ADR 0996): a publishing workflow gated on a repository NAME would publish
    // only from ours, and a white-label edition could never release.
    [Theory]
    [InlineData(".github/workflows/docker-publish.yml")]
    [InlineData(".github/workflows/desktop-packages.yml")]
    public void Publishing_is_gated_on_the_brands_release_repository(string relative)
    {
        var text = File.ReadAllText(Path.Combine(RepoPaths.Root(), relative.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Contains("scripts/brand-release-role.sh", text);
        Assert.DoesNotContain("github.repository == 'HebelConsulting/SimplArchive'", text);
    }

    // The release carries the manual the image serves (ADR 0997), named and chosen by one script for every edition.
    [Fact]
    public void A_release_carries_the_editions_manual()
    {
        var text = File.ReadAllText(Path.Combine(RepoPaths.Root(), ".github", "workflows", "desktop-packages.yml"));
        Assert.Contains("scripts/edition-manual.sh", text);
        Assert.Contains("\"$BRAND_FILE_STEM-Manual.pdf\"", text);
    }

    // Every release publishes the brand's chart (ADR 0998): packaged by the one script that names it from the brand,
    // pushed beside the images under /charts (a chart named like its image would collide with it), and attached.
    [Fact]
    public void A_release_publishes_the_brands_chart()
    {
        var text = File.ReadAllText(Path.Combine(RepoPaths.Root(), ".github", "workflows", "docker-publish.yml"));
        Assert.Contains("scripts/package-chart.sh \"$version\"", text);
        Assert.Contains("helm push \"$package\" \"oci://$BRAND_IMAGE_REGISTRY/charts\"", text);
        Assert.Contains("gh release upload \"$GITHUB_REF_NAME\" \"$package\"", text);
    }

    // Every image builds on the hosted runner — the self-hosted Mac runner ADR 1056 routed white-label editions to is
    // RETIRED (owner, 2026-12-01; ADR 1119). The edition's amd64-only platform choice stands as its own policy.
    [Fact]
    public void Every_editions_image_builds_on_the_hosted_runner()
    {
        var text = File.ReadAllText(Path.Combine(RepoPaths.Root(), ".github", "workflows", "docker-publish.yml"));
        Assert.Contains("runs-on: ubuntu-latest", text);
        Assert.DoesNotContain("\"self-hosted\", \"simplarchive-mac\"", text);   // the retired runner's routing
        Assert.Contains("needs.gate.outputs.white_label == 'true' && 'linux/amd64' || 'linux/amd64,linux/arm64'", text);
    }

    // A white-label edition's CI (ADR 0998): its tests get a stand-in manual under its own name, and its pushes run
    // only the fast tier. Without the first, its manual tests fail on a missing file; without the second, every
    // upstream sync spends the heavy tier on code upstream has already run.
    [Fact]
    public void A_white_label_edition_tests_with_a_stand_in_manual_and_dispatches_its_heavy_tier()
    {
        var text = File.ReadAllText(Path.Combine(RepoPaths.Root(), ".github", "workflows", "ci.yml"));
        Assert.Contains("scripts/edition-manual.sh --stand-in", text);
        Assert.Contains("github.event_name == 'push' && needs.fast.outputs.white_label != 'true'", text);
        Assert.Contains("workflow_dispatch:", text);
    }
}

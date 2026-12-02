using Alcifra.Theming;

namespace Alcifra.UnitTests;

// The pointer rules (ADR 1124), the same in Directory.Build.props, scripts/brand.sh and BrandSource: a document is a
// pointer exactly when it has "brand" and no "fileStem"; the value is relative to brand/ and inside the repository;
// the target is a brand document, never another pointer; a LEGACY full document is still read directly while the
// editions migrate.
public sealed class BrandSourceTests
{
    // Enough for the resolver: it decides by the presence of fileStem, not by full validity (Brand.Read owns that).
    private const string Full = """{"fileStem": "x", "name": "X"}""";

    private sealed class Sandbox : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("brand-source-").FullName;

        public Sandbox() => Directory.CreateDirectory(Path.Combine(Root, "brand"));

        public void Write(string relative, string json)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
        }

        public string Pointer(string value)
        {
            Write(Path.Combine("brand", "brand.json"), $$"""{"brand": "{{value}}"}""");
            return Path.Combine(Root, "brand", "brand.json");
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [Fact]
    public void A_legacy_full_document_resolves_to_its_own_directory()
    {
        using var sandbox = new Sandbox();
        sandbox.Write(Path.Combine("brand", "brand.json"), Full);

        var source = BrandSource.Resolve(Path.Combine(sandbox.Root, "brand", "brand.json"), sandbox.Root);

        Assert.Equal(Path.Combine(sandbox.Root, "brand"), source.Directory);
        Assert.Equal(Path.Combine(sandbox.Root, "brand", "brand.json"), source.File);
        Assert.Equal(Path.Combine(sandbox.Root, "brand", "assets"), source.AssetsDirectory);
    }

    [Fact]
    public void A_relative_pointer_resolves_to_the_source_directory()
    {
        using var sandbox = new Sandbox();
        sandbox.Write(Path.Combine("brand", "alcifra", "brand.json"), Full);

        var source = BrandSource.Resolve(sandbox.Pointer("./alcifra"), sandbox.Root);

        Assert.Equal(Path.Combine(sandbox.Root, "brand", "alcifra"), source.Directory);
        Assert.Equal(Path.Combine(sandbox.Root, "brand", "alcifra", "brand.json"), source.File);
    }

    [Fact]
    public void A_pointer_out_of_brand_into_the_withheld_tree_resolves()
    {
        using var sandbox = new Sandbox();
        sandbox.Write(Path.Combine("tools", "brands", "bund", "brand.json"), Full);

        var source = BrandSource.Resolve(sandbox.Pointer("../tools/brands/bund"), sandbox.Root);

        Assert.Equal(Path.Combine(sandbox.Root, "tools", "brands", "bund"), source.Directory);
    }

    [Theory]
    [InlineData("/etc/brand")]
    [InlineData("../../outside")]
    public void An_absolute_or_escaping_pointer_is_refused(string value)
    {
        using var sandbox = new Sandbox();
        var refusal = Assert.Throws<InvalidOperationException>(() => BrandSource.Resolve(sandbox.Pointer(value), sandbox.Root));
        Assert.Contains("ADR 1124", refusal.Message);
    }

    [Fact]
    public void A_pointer_with_more_than_its_destination_is_refused()
    {
        using var sandbox = new Sandbox();
        sandbox.Write(Path.Combine("brand", "alcifra", "brand.json"), Full);
        sandbox.Write(Path.Combine("brand", "brand.json"), """{"brand": "./alcifra", "name": "X"}""");

        var refusal = Assert.Throws<InvalidOperationException>(
            () => BrandSource.Resolve(Path.Combine(sandbox.Root, "brand", "brand.json"), sandbox.Root));
        Assert.Contains("exactly", refusal.Message);
    }

    [Fact]
    public void A_pointer_to_another_pointer_is_refused()
    {
        using var sandbox = new Sandbox();
        sandbox.Write(Path.Combine("brand", "inner", "brand.json"), """{"brand": "./alcifra"}""");
        sandbox.Write(Path.Combine("brand", "alcifra", "brand.json"), Full);

        var refusal = Assert.Throws<InvalidOperationException>(() => BrandSource.Resolve(sandbox.Pointer("./inner"), sandbox.Root));
        Assert.Contains("another pointer", refusal.Message);
    }

    [Fact]
    public void A_pointer_with_no_brand_json_at_its_target_is_refused()
    {
        using var sandbox = new Sandbox();
        Directory.CreateDirectory(Path.Combine(sandbox.Root, "brand", "empty"));

        var refusal = Assert.Throws<InvalidOperationException>(() => BrandSource.Resolve(sandbox.Pointer("./empty"), sandbox.Root));
        Assert.Contains("brand.json", refusal.Message);
    }

    // The repository's own pointer must resolve to a document Brand can actually read.
    [Fact]
    public void The_repositorys_pointer_resolves_to_a_readable_brand_document()
    {
        var source = BrandSource.Resolve(Path.Combine(RepoPaths.Root(), "brand", "brand.json"), RepoPaths.Root());

        using var stream = File.OpenRead(source.File);
        var brand = Brand.Read(stream);
        Assert.False(string.IsNullOrWhiteSpace(brand.Name));
        Assert.True(Directory.Exists(source.AssetsDirectory), $"{source.AssetsDirectory} does not exist.");
    }
}

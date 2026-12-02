using Alcifra.Theming;

namespace Alcifra.UnitTests;

/// <summary>
/// The brand's SOURCE directory as the tests see it (ADR 1124): brand/brand.json is a POINTER resolved by the one
/// .NET resolver, so a test never assumes the document sits at brand/ itself.
/// </summary>
internal static class BrandPaths
{
    private static readonly Lazy<BrandSource> Source = new(() =>
        BrandSource.Resolve(Path.Combine(RepoPaths.Root(), "brand", "brand.json"), RepoPaths.Root()));

    public static string Directory => Source.Value.Directory;

    public static string File => Source.Value.File;

    public static string Asset(string relative) => Path.Combine(Source.Value.AssetsDirectory, relative);
}

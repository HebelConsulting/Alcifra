using System.Text.Json;

namespace Alcifra.Theming;

/// <summary>
/// Where a brand's document lives (ADR 1124, pointer-only since ADR 1126): <c>brand/brand.json</c> is a POINTER —
/// <c>{"brand": "&lt;dir relative to brand/&gt;"}</c> — and the document itself sits once in a source directory
/// (<c>brand/alcifra/</c> for the product, <c>tools/brands/&lt;slug&gt;/</c> for an edition). A full brand document
/// at <c>brand/brand.json</c> is refused, naming the pointer form.
/// </summary>
/// <remarks>
/// <b>One resolver, three readers.</b> This class is the .NET half; <c>scripts/brand.sh</c> is the shell half and
/// the MSBuild properties in <c>Directory.Build.props</c> are the build half — all three implement the same four
/// rules: the value is relative to the directory holding the pointer; the target must stay inside the repository;
/// it must contain a brand document (a pointer to another pointer is refused); and a document is a pointer exactly
/// when it has <c>"brand"</c>, the pointer schema forbidding anything else beside it.
/// </remarks>
public sealed record BrandSource(string Directory, string File)
{
    /// <summary>The source's asset directory — the files <c>wordmark</c>/<c>mark</c>/<c>icon</c> name.</summary>
    public string AssetsDirectory => Path.Combine(Directory, "assets");

    /// <summary>The brand source named by the pointer at <paramref name="brandFile"/>.</summary>
    /// <param name="brandFile">The <c>brand/brand.json</c> to resolve.</param>
    /// <param name="containmentRoot">
    /// The repository root the source must stay inside; defaults to the parent of the brand file's directory.
    /// </param>
    public static BrandSource Resolve(string brandFile, string? containmentRoot = null)
    {
        var full = Path.GetFullPath(brandFile);
        using var document = JsonDocument.Parse(System.IO.File.ReadAllBytes(full));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("brand", out _))
        {
            throw new InvalidOperationException(
                $"{full} is a full brand document; it must be a pointer "
                + """{"brand": "<dir relative to brand/>"} naming its source directory (ADR 1126).""");
        }

        var properties = root.EnumerateObject().Select(p => p.Name).ToList();
        if (properties.Count != 1 || root.GetProperty("brand").ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException(
                $"{full} is a brand pointer with more than its destination; it must be exactly "
                + """{"brand": "<dir relative to brand/>"} (ADR 1126).""");
        }

        var value = root.GetProperty("brand").GetString()!;
        if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value))
        {
            throw new InvalidOperationException(
                $"{full} names '{value}', but a brand pointer must be a non-empty path RELATIVE to brand/ (ADR 1126).");
        }

        var brandDirectory = Path.GetDirectoryName(full)!;
        var target = Path.GetFullPath(Path.Combine(brandDirectory, value));
        var repository = Path.GetFullPath(containmentRoot ?? Path.GetDirectoryName(brandDirectory)!);
        var relative = Path.GetRelativePath(repository, target);
        if (Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{full} points outside the repository ('{value}'); a brand source must live inside it (ADR 1126).");
        }

        var targetFile = Path.Combine(target, "brand.json");
        if (!System.IO.File.Exists(targetFile))
        {
            throw new InvalidOperationException(
                $"{full} points at '{value}', which holds no brand.json — an edition needs the core sync that "
                + "carries tools/brands/<slug>/ (ADR 1126).");
        }

        using var nested = JsonDocument.Parse(System.IO.File.ReadAllBytes(targetFile));
        if (nested.RootElement.ValueKind == JsonValueKind.Object
            && nested.RootElement.TryGetProperty("brand", out _))
        {
            throw new InvalidOperationException(
                $"{full} points at another pointer ('{value}'); a pointer must name a brand document (ADR 1126).");
        }

        return new(target, targetFile);
    }
}

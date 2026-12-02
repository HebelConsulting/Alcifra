using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Alcifra.Theming;
using Json.Schema;

namespace Alcifra.UnitTests;

// The brand is ONE file, brand/brand.json (ADR 0989): what a person reads about the product and how it looks. A
// white-label build replaces that file; these tests make sure the build, the theme and the schema all read the same one.
public class BrandFileTests
{
    [Fact]
    public void The_shipped_brand_is_complete()
    {
        var brand = Brand.Shipped;
        Assert.False(string.IsNullOrWhiteSpace(brand.Name));
        Assert.False(string.IsNullOrWhiteSpace(brand.Publisher));
        Assert.Matches(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", brand.FileStem);
        Assert.Empty(ThemeTokensReader.Validate(ThemeTokensReader.Shipped));
    }

    [Fact]
    public void The_build_and_the_theme_name_the_product_from_the_same_file() =>
        Assert.Equal(Alcifra.Localization.ProductBuild.Name, Brand.Shipped.Name);

    [Fact]
    public void The_shipped_theme_carries_the_brands_name_and_colours()
    {
        Assert.Equal(Brand.Shipped.Name, ThemeTokensReader.Shipped.Name);
        Assert.Equal(Brand.Shipped.Colors.Light, ThemeTokensReader.Shipped.Light);
        Assert.Equal(Brand.Shipped.Colors.Dark, ThemeTokensReader.Shipped.Dark);
    }

    [Fact]
    public void A_field_the_brand_does_not_know_is_refused() =>
        Assert.ThrowsAny<JsonException>(() => Read(Shipped().Replace("\"publisher\":", "\"publsher\":")));

    [Fact]
    public void A_missing_field_is_refused() =>
        Assert.ThrowsAny<JsonException>(() => Read(Regex.Replace(Shipped(), @"""publisher""\s*:\s*""[^""]*"",", string.Empty)));

    [Fact]
    public void The_schema_requires_exactly_the_fields_the_brand_reads()
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root(), "brand", "brand.schema.json")));
        var required = schema.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToHashSet();
        var described = schema.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet();
        // A field with a default (colorVariants, #2319) may be left out, so the schema describes it without requiring it.
        var optional = typeof(Brand).GetConstructors().Single().GetParameters().Where(p => p.HasDefaultValue).Select(p => p.Name).ToHashSet();
        var fields = typeof(Brand).GetProperties()
            .Select(p => (p.Name, Json: p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
                .Cast<System.Text.Json.Serialization.JsonPropertyNameAttribute>().SingleOrDefault()?.Name))
            .Where(f => f.Json is not null).ToList();
        Assert.Equal(fields.Where(f => !optional.Contains(f.Name)).Select(f => f.Json).ToHashSet(), required);
        Assert.Subset(described, fields.Select(f => f.Json!).ToHashSet());
    }

    private static string Shipped() => File.ReadAllText(BrandPaths.File);

    // A real JSON-Schema run over the SHIPPED file (core #2516, survey 2026-12-01, owner-approved): the field-set
    // test above proves the schema matches what Brand reads, and System.Text.Json refuses unknown fields — but the
    // schema's types, patterns and lengths were unenforced assertions until this.
    private static JsonSchema ReadSchema() =>
        JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoPaths.Root(), "brand", "brand.schema.json")));

    [Fact]
    public void The_shipped_brand_file_validates_against_its_schema()
    {
        using var document = JsonDocument.Parse(Shipped());
        var evaluation = ReadSchema().Evaluate(document.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(evaluation.IsValid, "brand/brand.json violates brand/brand.schema.json:\n" + evaluation);
    }

    // The pointer (ADR 1124): brand/brand.json names the ONE directory the brand's document lives in, and nothing else.
    [Fact]
    public void The_pointer_file_validates_against_the_pointer_schema()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root(), "brand", "brand.json")));
        var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoPaths.Root(), "brand", "brand-pointer.schema.json")));
        var evaluation = schema.Evaluate(document.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(evaluation.IsValid, "brand/brand.json violates brand/brand-pointer.schema.json:\n" + evaluation);
    }

    [Fact]
    public void The_pointer_schema_refuses_extra_keys_absolute_values_and_an_empty_pointer()
    {
        var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(RepoPaths.Root(), "brand", "brand-pointer.schema.json")));
        foreach (var json in new[] { """{"brand": "./alcifra", "name": "X"}""", """{"brand": "/etc/x"}""", """{}""" })
        {
            using var document = JsonDocument.Parse(json);
            Assert.False(schema.Evaluate(document.RootElement, new EvaluationOptions()).IsValid, json);
        }
    }

    [Fact]
    public void The_validator_sees_what_the_field_set_comparison_cannot()
    {
        // Without this half, a schema that matched everything would make the test above pass vacuously: a wrong
        // TYPE keeps the same key set (the comparison cannot see it) and must not validate.
        using var mutated = JsonDocument.Parse(Regex.Replace(Shipped(), "\"fileStem\"\\s*:\\s*\"[^\"]*\"", "\"fileStem\": 5"));
        Assert.False(ReadSchema().Evaluate(mutated.RootElement, new EvaluationOptions()).IsValid);
    }

    private static Brand Read(string json) => Brand.Read(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    // The imprint every edition shows (ADR 0995): a publisher and an address to reach it.
    [Fact]
    public void The_imprint_names_a_publisher_and_a_support_address()
    {
        var imprint = Brand.Shipped.Imprint;
        Assert.NotEmpty(imprint.Lines);
        Assert.All(imprint.Lines, line => Assert.False(string.IsNullOrWhiteSpace(line)));
        Assert.Matches(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", imprint.Contact);
    }
}

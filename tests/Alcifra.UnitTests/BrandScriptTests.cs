using System.Diagnostics;
using Alcifra.Theming;

namespace Alcifra.UnitTests;

// scripts/brand.sh is the ONE shell reader of the brand (ADR 0994), and it resolves the pointer itself (ADR 1124,
// pointer-only since ADR 1126).
// This holds the two readers to each other: the shell's BRAND_DIR/BRAND_NAME must equal the .NET resolver's, or a
// package would be named from one brand while the binary embeds another. Windows dev machines have no bash; the CI
// unit tier is Linux, where this runs.
public class BrandScriptTests
{
    [Fact]
    public void The_scripts_resolver_and_the_dotnet_resolver_agree()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = RepoPaths.Root(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--noprofile");
        start.ArgumentList.Add("--norc");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("""source scripts/brand.sh && printf '%s\n%s\n' "$BRAND_DIR" "$BRAND_NAME" """);

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"scripts/brand.sh failed:\n{stderr}");

        var lines = stdout.TrimEnd('\n').Split('\n');
        Assert.Equal(BrandPaths.Directory, lines[0]);
        Assert.Equal(Brand.Shipped.Name, lines[1]);
    }
}

using System.Text;

namespace Alcifra.UnitTests;

// #2857: the old product prefix is retired from environment variables. The test module's variables are
// ALCIFRA_TESTMODULE_*, the private client tool reads ALCIFRA_CLIENT_ID/SECRET, and the operator script and the
// installation manual use ALCIFRA_URL. This guard scans the repository so the old prefix cannot return in code,
// configuration, scripts or documentation.
public sealed class RetiredEnvPrefixGuardTests
{
    // Assembled rather than written whole so this file does not match its own scan.
    private static readonly byte[] Retired = [.. "SIMPLARCHIVE"u8, (byte)'_'];

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.Ordinal)
    {
        ".git", ".work-logs", "bin", "obj", "node_modules", ".playwright", "backups", "artifacts", "dist",
    };

    [Fact]
    public void No_file_uses_the_retired_old_product_environment_prefix()
    {
        var root = RepoPaths.Root();
        var offenders = new List<string>();
        var scanned = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(SkippedDirectories.Contains))
            {
                continue;
            }

            if (new FileInfo(file).Length > 50_000_000)
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(file);
            }
            catch (IOException)
            {
                continue;
            }

            scanned++;
            if (bytes.AsSpan().IndexOf(Retired) >= 0)
            {
                offenders.Add(relative);
            }
        }

        var prefix = Encoding.ASCII.GetString(Retired);
        Assert.True(scanned > 0, "No file was scanned — the repository layout has moved, so this guard checks nothing.");
        Assert.True(offenders.Count == 0,
            $"These files still use the retired {prefix} prefix (rename to ALCIFRA_):\n  {string.Join("\n  ", offenders)}");
    }
}

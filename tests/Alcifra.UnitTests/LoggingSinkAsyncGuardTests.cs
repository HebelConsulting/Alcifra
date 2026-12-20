using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The standing principle "logging sinks are always asynchronous" (ADR 1227), as a guard.
//
// A synchronous I/O sink writes to Console.Out or a shared file under one lock; when stdout backs up or the disk
// stalls, the thread holding that lock blocks, every thread that logs queues behind it and the process stops
// serving — which is what the 2026-12-20 benchmark night showed. Every I/O-backed sink (console, file, network)
// is therefore wrapped in the async sink. Named exceptions carry `sink exception` on their line: the bootstrap
// logger before the host exists, and an in-memory sink (which is not an I/O sink and is not matched here).
public sealed class LoggingSinkAsyncGuardTests
{
    private static readonly string[] Roots = ["src", "tools"];

    private static readonly Regex SyncIoSink = new(
        @"\.\s*WriteTo\s*\.\s*(?:Console|File)\s*\(", RegexOptions.Compiled);

    private const string ExceptionMarker = "sink exception";

    [Fact]
    public void Every_io_logging_sink_is_asynchronous_except_the_marked_exceptions()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var sources = Sources(root);
        Assert.True(sources.Any(s => s.Text.Contains("WriteTo.Async", StringComparison.Ordinal)),
            "No WriteTo.Async call found — the scan is looking at the wrong tree and would pass vacuously.");

        var offenders = sources
            .SelectMany(s => s.Text.Split('\n')
                .Select((line, index) => (line, number: index + 1))
                .Where(l => !l.line.TrimStart().StartsWith("//", StringComparison.Ordinal)
                    && SyncIoSink.IsMatch(l.line)
                    && !l.line.Contains(ExceptionMarker, StringComparison.Ordinal))
                .Select(l => $"{s.Path}:{l.number}: {l.line.Trim()}"))
            .ToList();

        Assert.True(offenders.Count == 0,
            "A synchronous I/O log sink can freeze the whole process when stdout backs up or the disk stalls (ADR 1227). "
            + "Wrap it in WriteTo.Async(sink => sink.Console/File(...), bufferSize: 50_000, blockWhenFull: false). Only a "
            + "named exception (the bootstrap logger, or a hard-crash handler's dedicated synchronous sink) may stay "
            + "synchronous, marked `sink exception` on its line:\n  "
            + string.Join("\n  ", offenders));
    }

    private static List<(string Path, string Text)> Sources(string root)
    {
        var result = new List<(string, string)>();
        foreach (var dir in Roots.Select(r => Path.Combine(root, r)).Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
            {
                result.Add((Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllText(file)));
            }
        }

        return result;
    }
}

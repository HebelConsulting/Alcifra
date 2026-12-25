using System.Diagnostics;
using System.Globalization;

namespace Alcifra.Api.Documents;

/// <summary>
/// Per-stage stopwatch for one <see cref="DocumentFinalizer.FinalizeAsync"/> pass (#2851). Each
/// <see cref="Mark"/> closes the stage that began at the previous mark, so the caller only names the stages in
/// order. The final line is logged at Warning when the pass is slow — naming the dominating stage — and at Debug
/// otherwise, so a benchmark run can name the cost without every normal upload adding an Information line.
/// </summary>
internal sealed class FinalizeStageTimings(
    ILogger logger,
    Guid versionId,
    Guid documentId,
    TimeSpan? slowTotalThreshold = null,
    TimeSpan? slowStageThreshold = null)
{
    internal static readonly TimeSpan DefaultSlowTotalThreshold = TimeSpan.FromMilliseconds(1500);
    internal static readonly TimeSpan DefaultSlowStageThreshold = TimeSpan.FromMilliseconds(500);

    private readonly TimeSpan _slowTotalThreshold = slowTotalThreshold ?? DefaultSlowTotalThreshold;
    private readonly TimeSpan _slowStageThreshold = slowStageThreshold ?? DefaultSlowStageThreshold;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly List<(string Name, TimeSpan Elapsed)> _stages = [];
    private readonly Dictionary<string, string> _notes = [];
    private TimeSpan _lastMark;

    /// <summary>Closes the stage that started at the previous mark (or at the start of the pass).</summary>
    public void Mark(string stage)
    {
        var elapsed = _stopwatch.Elapsed;
        _stages.Add((stage, elapsed - _lastMark));
        _lastMark = elapsed;
    }

    /// <summary>Attaches a detail to an already-marked stage (e.g. how much of it was database work), #3034.</summary>
    public void Note(string stage, string detail) => _notes[stage] = detail;

    /// <summary>Logs the pass once every stage has been marked.</summary>
    public void Log()
    {
        var total = _stopwatch.Elapsed;
        var trace = Alcifra.Application.Abstractions.RequestPhaseTrace.Current;
        trace?.AddFinalize(total, _stages);
        (string Name, TimeSpan Elapsed) dominant = _stages.Count > 0 ? _stages.MaxBy(s => s.Elapsed) : ("none", TimeSpan.Zero);
        var dominantName = dominant.Name;
        var dominantElapsed = dominant.Elapsed;
        var summary = string.Join(
            ", ",
            _stages.Select(s => $"{s.Name}={FormatMilliseconds(s.Elapsed)}ms"));
        var notes = _notes.Count == 0 ? "none" : string.Join("; ", _notes.Select(n => $"{n.Key}: {n.Value}"));
        var requestId = trace?.CorrelationId ?? "none";

        if (total >= _slowTotalThreshold || dominantElapsed >= _slowStageThreshold)
        {
            logger.LogWarning(
                "Finalize of version {VersionId} of document {DocumentId} took {TotalMs} ms (slow: total >= {TotalThresholdMs} ms or a stage >= {StageThresholdMs} ms); dominant stage {DominantStage} ({DominantMs} ms); stages: {Stages}; stage notes: {StageNotes}; request {RequestId}",
                versionId,
                documentId,
                FormatMilliseconds(total),
                FormatMilliseconds(_slowTotalThreshold),
                FormatMilliseconds(_slowStageThreshold),
                dominantName,
                FormatMilliseconds(dominantElapsed),
                summary,
                notes,
                requestId);
            return;
        }

        logger.LogDebug(
            "Finalize of version {VersionId} of document {DocumentId} took {TotalMs} ms; dominant stage {DominantStage} ({DominantMs} ms); stages: {Stages}; stage notes: {StageNotes}; request {RequestId}",
            versionId,
            documentId,
            FormatMilliseconds(total),
            dominantName,
            FormatMilliseconds(dominantElapsed),
            summary,
            notes,
            requestId);
    }

    private static string FormatMilliseconds(TimeSpan value) =>
        value.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture);
}

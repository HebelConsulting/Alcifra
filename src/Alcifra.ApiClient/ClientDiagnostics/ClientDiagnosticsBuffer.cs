using System.Text.Json;
using Alcifra.Presentation;

namespace Alcifra.ApiClient.ClientDiagnostics;

/// <summary>
/// A client's rolling log (#2684, ADR 1146): bounded in memory (the last <see cref="MaxEntries"/> lines, at most
/// <see cref="MaxAge"/> old) and persisted best-effort to one JSON-lines file, so an error that happened BEFORE the
/// administrator switched collection on is still there to send — which is the whole point of capturing at all. Never
/// the payloads: the sources capture the lines the app already logs, and the standing "never log secrets" rule is
/// theirs.
/// </summary>
public sealed class ClientDiagnosticsBuffer
{
    /// <summary>Caps the phone and the desktop run with; well under the server's per-user keep, so one busy week cannot fill it.</summary>
    public const int MaxEntries = 2_000;

    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private readonly Lock _gate = new();
    private readonly List<ClientDiagnosticEntry> _entries = [];
    private readonly string? _file;

    /// <param name="file">Where the buffer persists, or null for memory only (tests). Best-effort: a file that cannot
    /// be written must never stop the app, so failures are swallowed — the memory copy still works.</param>
    public ClientDiagnosticsBuffer(string? file = null)
    {
        _file = file;
        if (_file is not null)
        {
            Load();
        }
    }

    public int Count
    {
        get { lock (_gate) { return _entries.Count; } }
    }

    public void Add(ClientDiagnosticEntry entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
            Trim();
            Append(entry);
        }
    }

    /// <summary>The entries at or above <paramref name="level"/>, oldest first — what a batch is made of.</summary>
    public IReadOnlyList<ClientDiagnosticEntry> AtOrAbove(ClientDiagnosticLevel level)
    {
        lock (_gate)
        {
            Trim();
            return [.. _entries.Where(e => e.Level >= level)];
        }
    }

    /// <summary>Forgets entries that were sent (the server accepted or dropped them; either way they are its call now).</summary>
    public void Remove(IReadOnlyCollection<ClientDiagnosticEntry> sent)
    {
        if (sent.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            var ids = sent.ToHashSet();
            _entries.RemoveAll(ids.Contains);
        }

        Rewrite();
    }

    private void Trim()
    {
        var cutoff = DateTimeOffset.UtcNow - MaxAge;
        _entries.RemoveAll(e => e.Time < cutoff);
        if (_entries.Count > MaxEntries)
        {
            _entries.RemoveRange(0, _entries.Count - MaxEntries);
        }
    }

    private void Load()
    {
        try
        {
            if (_file is null || !File.Exists(_file))
            {
                return;
            }

            foreach (var line in File.ReadLines(_file).TakeLast(MaxEntries))
            {
                if (JsonSerializer.Deserialize<ClientDiagnosticEntry>(line) is { } entry)
                {
                    _entries.Add(entry);
                }
            }

            Trim();
        }
        catch (Exception)
        {
            // A corrupt or unreadable file costs the history, never the app.
            _entries.Clear();
        }
    }

    private void Append(ClientDiagnosticEntry entry)
    {
        try
        {
            if (_file is not null)
            {
                File.AppendAllText(_file, JsonSerializer.Serialize(entry) + Environment.NewLine);
            }
        }
        catch (Exception)
        {
            // Best-effort persistence; the memory copy is authoritative for this run.
        }
    }

    private void Rewrite()
    {
        try
        {
            if (_file is not null)
            {
                File.WriteAllLines(_file, _entries.Select(e => JsonSerializer.Serialize(e)));
            }
        }
        catch (Exception)
        {
            // Same trade as Add: the file is an aid, not the truth.
        }
    }
}

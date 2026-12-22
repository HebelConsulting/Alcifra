using System.IO.Compression;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Where an archive in the export layout (core ADR 0347) is read from: a zip (an exported <c>.simplarchive</c>) or a
/// directory (the phone's offline cache), behind one interface so the responder reads both the same way (owner
/// decision 2026-10-13, #1697). Paths are the layout's own, with forward slashes: <c>manifest.json</c>,
/// <c>tree/documents.jsonl</c>, <c>blobs/&lt;sha256&gt;</c>.
/// </summary>
public interface IArchiveStorage
{
    /// <summary>The entry's bytes, or null when the archive has no such entry. Asynchronous because opening one can wait
    /// for the user (a cached document sealed to their card asks for it).</summary>
    Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>The archive's entry paths under <paramref name="prefix"/>, ordered ordinally; empty where the storage
    /// cannot list. A module section is merged and opened file by file, so a storage that can list exposes them.</summary>
    Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>An archive read from a zip (an exported <c>.simplarchive</c>, or the server's export download).</summary>
public sealed class ZipArchiveStorage(byte[] zip) : IArchiveStorage
{
    public Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(Read(path));

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return Task.FromResult<IReadOnlyList<string>>([.. archive.Entries.Select(e => e.FullName)
            .Where(path => path.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)]);
    }

    private byte[]? Read(string path)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        if (archive.GetEntry(path) is not { } entry)
        {
            return null;
        }

        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}

/// <summary>An archive zip read from disk one entry at a time, so an export download is never held whole in memory.</summary>
public sealed class ZipFileArchiveStorage(string filePath) : IArchiveStorage
{
    public async Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.GetEntry(path) is not { } entry)
        {
            return null;
        }

        await using var stream = entry.Open();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
    {
        using var archive = new ZipArchive(File.OpenRead(filePath), ZipArchiveMode.Read);
        return Task.FromResult<IReadOnlyList<string>>([.. archive.Entries.Select(e => e.FullName)
            .Where(path => path.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)]);
    }
}

/// <summary>
/// An archive read from a directory, each file passed through <paramref name="open"/> on the way out: the phone's
/// cache keeps every file encrypted on its own (AlcifraMobile #5), and decrypts here, asking for the user's card
/// where a file is sealed to it. Null for plain files.
/// </summary>
public sealed class DirectoryArchiveStorage(string directory, Func<string, byte[], CancellationToken, Task<byte[]>>? open = null) : IArchiveStorage
{
    /// <summary>A directory whose files open without waiting for anybody.</summary>
    public DirectoryArchiveStorage(string directory, Func<string, byte[], byte[]> open)
        : this(directory, (path, bytes, _) => Task.FromResult(open(path, bytes)))
    {
    }

    public async Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(Path.Combine(directory, path));
        // An entry path never leaves the archive's directory, whatever a link says.
        if (!full.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(full))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(full, cancellationToken);
        return open is null ? bytes : await open(path, bytes, cancellationToken);
    }

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        return Task.FromResult<IReadOnlyList<string>>([.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(path => path.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)]);
    }
}

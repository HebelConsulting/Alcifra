using System.IO.Compression;

namespace Alcifra.Api.Documents;

/// <summary>
/// A module section's writer (ABI 2.6, #2646): one zip entry at a time under the section's prefix, streamed end to
/// end, with entries and plaintext bytes counted for the archive's own record.
/// </summary>
internal sealed class ZipSectionWriter(ZipArchive archive, string prefix, Func<byte[], byte[]>? seal = null) : Alcifra.ModuleAbi.IModuleOfflineSectionWriter
{
    public int Entries { get; private set; }

    public long Bytes { get; private set; }

    public Task<Stream> BeginEntryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var relative = relativePath.Replace('\\', '/').TrimStart('/');
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Split('/').Any(segment => segment == ".."))
        {
            throw new InvalidOperationException($"The section entry '{relativePath}' must be a path under the section's prefix.");
        }

        var path = $"{prefix.TrimEnd('/')}/{relative}";
        Entries++;
        if (seal is null)
        {
            var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            return Task.FromResult<Stream>(new CountingStream(entry.Open(), count => Bytes += count));
        }

        // One entry is held while it is sealed: the envelope primitive is one-shot, the standing streaming rule's named
        // exception, and the buffer is bounded by this entry alone, never the section (#2646 slice 3).
        return Task.FromResult<Stream>(new SealedSectionStream(seal, sealedBytes =>
        {
            var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
            using var stream = entry.Open();
            stream.Write(sealedBytes);
        }, count => Bytes += count));
    }

    /// <summary>Counts what the module writes; the entry stream stays write-only.</summary>
    private sealed class CountingStream(Stream inner, Action<long> counted) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            counted(count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            counted(buffer.Length);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer, offset, count, cancellationToken);
            counted(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            counted(buffer.Length);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }

    /// <summary>Buffers one module entry and seals it through the archive's seal function on close.</summary>
    private sealed class SealedSectionStream(Func<byte[], byte[]> seal, Action<byte[]> write, Action<long> counted) : Stream
    {
        private readonly MemoryStream _inner = new();
        private bool _done;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => !_done;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            counted(count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _inner.Write(buffer);
            counted(buffer.Length);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await _inner.WriteAsync(buffer, offset, count, cancellationToken);
            counted(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _inner.WriteAsync(buffer, cancellationToken);
            counted(buffer.Length);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_done)
            {
                _done = true;
                write(seal(_inner.ToArray()));
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_done)
            {
                _done = true;
                write(seal(_inner.ToArray()));
            }

            await base.DisposeAsync();
        }
    }
}

using Alcifra.Application.Abstractions;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// The request-scoped grant that lets a registered source exporter's incremental batch apply normal edits to a
/// document inside its registered target (ADR 1242, slice 4). The batch service already proved the entry's
/// document(s) are inside the target and carry the target's source archive id; without this grant the exporter's
/// Import-only service account would be refused every rename, move, index edit or delete by the document ACL.
/// Only active for the one scoped operation call, never for a user batch or a document outside the target.
/// </summary>
public sealed class SourceExporterAccessGrant
{
    private bool _active;
    public bool Active => _active;

    public IDisposable Begin()
    {
        _active = true;
        return new Scope(this);
    }

    private sealed class Scope(SourceExporterAccessGrant owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner._active = false;
        }
    }

    public static EffectiveRights FullRights { get; } =
        new(true, true, true, true, true, true, true, true, true);
}

using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Auth;

/// <summary>
/// Gives OpenIddict's Entity Framework Core stores a context bound to the PRIMARY data source, independently of
/// the request's read route (ADR 1260). Token and authorization entry validation runs on every authenticated
/// request; judging a revoked token against a lagging replica would break ADR 0895's "a revoked token fails on
/// its next request", while a separate primary context leaves the request's own <see cref="AlcifraDbContext"/>
/// free to read an eligible GET from the replica.
/// </summary>
public sealed class PrimaryOpenIddictContext(PrimaryDbContextFactory factory) : IOpenIddictEntityFrameworkCoreContext, IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private AlcifraDbContext? _context;

    public ValueTask<DbContext> GetDbContextAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<DbContext>(cancellationToken);
        }

        AlcifraDbContext context;
        lock (_gate)
        {
            context = _context ??= factory.Create();
        }

        return ValueTask.FromResult<DbContext>(context);
    }

    public void Dispose() => _context?.Dispose();

    public async ValueTask DisposeAsync()
    {
        if (_context is { } context)
        {
            await context.DisposeAsync();
        }
    }
}

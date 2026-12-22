using Microsoft.EntityFrameworkCore;

namespace Alcifra.Infrastructure.Persistence;

// Source exporter identities (ADR 1231, slice 1): dedicated ServiceAccounts with an administrator-registered
// signing certificate, separate from the reader certificate registry.
public partial class AlcifraDbContext
{
    public DbSet<Alcifra.Domain.SourceExporters.SourceExporter> SourceExporters => Set<Alcifra.Domain.SourceExporters.SourceExporter>();
}

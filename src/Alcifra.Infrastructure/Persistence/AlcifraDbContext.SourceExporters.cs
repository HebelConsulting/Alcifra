using Microsoft.EntityFrameworkCore;

namespace Alcifra.Infrastructure.Persistence;

// Source exporter identities (ADR 1231, slice 1): dedicated ServiceAccounts with an administrator-registered
// signing certificate, separate from the reader certificate registry.
public partial class AlcifraDbContext
{
    public DbSet<Alcifra.Domain.SourceExporters.SourceExporter> SourceExporters => Set<Alcifra.Domain.SourceExporters.SourceExporter>();
    public DbSet<Alcifra.Domain.SourceExporters.SourceExporterTarget> SourceExporterTargets => Set<Alcifra.Domain.SourceExporters.SourceExporterTarget>();
    public DbSet<Alcifra.Domain.SourceExporters.SourceExporterEntityLink> SourceExporterEntityLinks => Set<Alcifra.Domain.SourceExporters.SourceExporterEntityLink>();
}

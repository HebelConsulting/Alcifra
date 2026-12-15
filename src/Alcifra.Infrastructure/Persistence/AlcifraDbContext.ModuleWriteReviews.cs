using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Persistence;

public partial class AlcifraDbContext
{
    // Modules that vet writes to their own masks before the save (ABI 2.8, ADR 1179). Optional like module projections,
    // so the design-time factory and DI-less tests keep working.
    private readonly IModuleDocumentWriteReviewer? _moduleWriteReviews;
}

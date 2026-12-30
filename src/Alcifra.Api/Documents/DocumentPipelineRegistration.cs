using Microsoft.Extensions.DependencyInjection;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Documents;

/// <summary>
/// The document pipeline's registrations — the finalizer, its classifiers, the note composer and the typed-item
/// writer — lifted out of <c>Program.cs</c> when that composition root reached the standing 1000-line ceiling
/// (#2810; ADRs 0572/0732): the pieces are read together, so they are registered together.
/// </summary>
public static class DocumentPipelineRegistration
{
    public static IServiceCollection AddDocumentPipeline(this IServiceCollection services)
    {
        services.AddScoped<CalendarContactClassifier>();
        services.AddScoped<EmailClassifier>();
        services.AddScoped<InvoiceClassifier>();
        // Lets Infrastructure run the Api's finalize (ADR 0781) — how a module's content replace re-enters
        // classification instead of storing bytes nobody re-reads. Resolved lazily inside; see the adapter.
        services.AddScoped<IDocumentVersionFinalizer, DocumentVersionFinalizerAdapter>();
        // Composing a note as the .eml a notes client expects (#564) — the workbench's "New note" meets the
        // IMAP write path at one shape, written down in one place.
        services.AddScoped<NoteComposer>();
        services.AddScoped<DocumentFinalizer>();
        // Files a typed item's bytes — a new entry, or a new version of one (#1133). Shared, because editing
        // ONE occurrence of a series does both in a single request.
        services.AddScoped<TypedItemWriter>();
        // The listing-row projection shared by the children listing and the finalize response (ADR 1276).
        services.AddScoped<DocumentSummaryRowBuilder>();
        // The detail pane's companion reads: mask/index-data builders, the versions list, and their panel.
        services.AddScoped<DocumentMetadataReader>();
        services.AddScoped<DocumentVersionListReader>();
        services.AddScoped<DocumentDetailPanelReader>();
        services.AddScoped<DocumentVersionStarter>();
        services.AddScoped<DuplicateDocumentFinder>();
        services.AddScoped<Alcifra.Api.Documents.Operations.DocumentUploadStartOperation>();
        // The typed-entry row a contact or appointment collection lists (ADR 1280).
        services.AddScoped<TypedEntryRowBuilder>();
        // The intray listing row shared by the listing and the intray object operations (ADR 1280).
        services.AddScoped<Alcifra.Api.Intray.IntrayItemRowBuilder>();
        return services;
    }
}

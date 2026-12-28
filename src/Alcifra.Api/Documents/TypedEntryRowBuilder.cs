using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.CalDav;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>
/// Builds the typed-entry listing row a contact or appointment collection returns (ADR 1280, issue #3085):
/// the create and edit paths answer with the same shape the typed listing produces, so a client can replace
/// its row without re-listing the collection.
/// </summary>
public sealed class TypedEntryRowBuilder(AlcifraDbContext dbContext, IDavCollectionKindRegistry kinds)
{
    public async Task<TypedItemsController.ContactEntryResource?> BuildContactAsync(
        Guid documentId, CancellationToken cancellationToken)
    {
        if (await FindAsync(documentId, cancellationToken) is not var (id, name, parentId))
        {
            return null;
        }

        var fields = await FieldsOfAsync(id, cancellationToken);
        var hasPhoto = fields.GetValueOrDefault("Photo") is not null;
        var entry = new TypedItemsController.ContactEntryResource
        {
            Id = id,
            Name = name,
            FullName = fields.GetValueOrDefault("Full name"),
            Email = fields.GetValueOrDefault("Email"),
            Phone = fields.GetValueOrDefault("Phone"),
            Organization = fields.GetValueOrDefault("Organization"),
            HasPhoto = hasPhoto,
        };
        entry.Links.Add(new Link("self", $"/api/documents/{id}", "GET"));
        if (parentId is { } parent)
        {
            entry.Links.Add(new Link("parent", $"/api/documents/{parent}", "GET"));
        }

        if (hasPhoto)
        {
            entry.Links.Add(new Link("photo", DocumentContactCardController.PhotoHref(id), "GET"));
        }

        return entry;
    }

    public async Task<TypedItemsController.AppointmentEntryResource?> BuildAppointmentAsync(
        Guid documentId, CancellationToken cancellationToken)
    {
        if (await FindAsync(documentId, cancellationToken) is not var (id, name, parentId))
        {
            return null;
        }

        var kind = await KindOfAsync(parentId, cancellationToken);
        var fields = await FieldsOfAsync(id, cancellationToken);
        var startField = kind?.StartFieldName ?? "Start";
        var endField = kind?.EndFieldName ?? "End";
        var start = fields.GetValueOrDefault(startField);
        var entry = new TypedItemsController.AppointmentEntryResource
        {
            Id = id,
            Name = name,
            Start = start,
            End = fields.GetValueOrDefault(endField),
            Location = fields.GetValueOrDefault("Location"),
            AllDay = start is not null && !start.Contains('T', StringComparison.Ordinal),
            Repeats = fields.GetValueOrDefault("Repeats"),
            Exceptions = fields.GetValueOrDefault("Exceptions"),
        };
        entry.Links.Add(new Link("self", $"/api/documents/{id}", "GET"));
        if (parentId is { } parent)
        {
            entry.Links.Add(new Link("parent", $"/api/documents/{parent}", "GET"));
        }

        entry.Links.Add(new Link("appointment", $"/api/documents/{id}/appointment", "GET"));
        return entry;
    }

    private async Task<(Guid Id, string Name, Guid? ParentId)?> FindAsync(Guid documentId, CancellationToken cancellationToken) =>
        await dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Name, d.ParentId })
            .SingleOrDefaultAsync(cancellationToken) is { } row
            ? (row.Id, row.Name, row.ParentId)
            : null;

    private async Task<Dictionary<string, string>> FieldsOfAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var values = await dbContext.FieldValues
            .Where(fv => fv.DocumentId == documentId)
            .Join(
                dbContext.FieldDefinitions,
                fv => fv.FieldDefinitionId,
                fd => fd.Id,
                (fv, fd) => new { fd.Name, fv.Value })
            .ToListAsync(cancellationToken);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            if (value.Value is { Length: > 0 } text)
            {
                fields.TryAdd(value.Name, text);
            }
        }

        return fields;
    }

    private async Task<DavCollectionKind?> KindOfAsync(Guid? parentId, CancellationToken cancellationToken)
    {
        if (parentId is not { } parent)
        {
            return null;
        }

        var folderMaskId = await dbContext.Documents
            .Where(d => d.Id == parent)
            .Join(
                dbContext.MaskVersions,
                d => d.MaskVersionId,
                mv => mv.Id,
                (_, mv) => (Guid?)mv.MaskId)
            .FirstOrDefaultAsync(cancellationToken);
        return kinds.ForFolderMask(folderMaskId);
    }
}

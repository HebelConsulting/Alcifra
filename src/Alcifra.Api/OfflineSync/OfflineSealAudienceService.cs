using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Audience;
using Alcifra.Api.Certificates;
using Alcifra.Api.Documents;
using Alcifra.Api.Errors.Exceptions.Audience;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Supplies the public recipient certificates an offline client needs to seal a new or merged sealed-content version
/// at sync time (ADR 1230 slice 7): an existing document's effective audience, or the audience a proposed new sealed
/// document will have (its creator as first manager, or the personal-space owner). The bytes and keys never pass
/// through here; the client seals the version itself and the server only checks its envelope shape at filing.
/// </summary>
public sealed class OfflineSealAudienceService(
    AlcifraDbContext dbContext,
    ContentAudience audience,
    DocumentAccessService access,
    ReaderCertificateSet readerCertificates,
    ICurrentUserAccessor currentUser,
    IModuleMaskDeclarations moduleMasks)
{
    public async Task<OfflineSealAudienceResource> GetAsync(
        Guid? documentId, Guid? parentId, Guid? maskId, CancellationToken cancellationToken)
    {
        if (documentId is { } existing && parentId is null && maskId is null)
        {
            return await ForDocumentAsync(existing, cancellationToken);
        }

        if (documentId is null && parentId is { } parent && maskId is { } mask)
        {
            return await ForNewDocumentAsync(parent, mask, cancellationToken);
        }

        throw new OfflineSealAudienceInvalidException(
            "Name a documentId, or both parentId and maskId for a proposed sealed document.");
    }

    private async Task<OfflineSealAudienceResource> ForDocumentAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var root = await audience.RootOfAsync(documentId, cancellationToken) ?? throw new NoAudienceException();
        if (!(await access.GetCallerRightsAsync(root.DocumentId, cancellationToken)).CanSee)
        {
            throw new NoAudienceException();
        }

        var members = await audience.EffectiveAsync(root, cancellationToken);
        return new OfflineSealAudienceResource
        {
            DocumentId = root.DocumentId,
            Kind = root.Kind switch
            {
                AudienceKind.PasswordStore => "password-store",
                AudienceKind.CiCdStore => "cicd-store",
                _ => "sealed-document",
            },
            IsPersonal = root.PersonalOwnerId is not null,
            Recipients = [.. members.Select(m => new ContentAudienceRecipient
            {
                UserId = m.UserId,
                DisplayName = m.DisplayName,
                IsManager = m.IsManager,
                CertificatePems = [.. m.CertificatePems],
            })],
            Links = [new Link("self", $"/api/offline-sync/seal-audience?documentId={documentId}", "GET")],
        };
    }

    private async Task<OfflineSealAudienceResource> ForNewDocumentAsync(
        Guid parentId, Guid maskId, CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } callerId)
        {
            throw new OfflineSealAudienceInvalidException(
                "Only a signed-in user can ask for the seal audience of a proposed new document.");
        }

        var parent = await dbContext.Documents.AsNoTracking()
            .Where(d => d.Id == parentId)
            .Select(d => new { d.PersonalRootOwnerId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw DocumentNotFoundException.NotFound();
        if (!(await access.GetCallerRightsAsync(parentId, cancellationToken)).CanCreateSubItems)
        {
            throw new DocumentAccessDeniedException("create sealed children in");
        }

        var isSealedDocument = maskId == WellKnownMaskIds.SealedDocument;
        var isModuleSealed = !WellKnownMaskIds.SealedContentMasks.ContainsKey(maskId)
            && moduleMasks.SealedContent.Contains(maskId);
        if (!isSealedDocument && !isModuleSealed)
        {
            throw new OfflineSealAudienceInvalidException(
                "A proposed sealed document must wear SealedDocument or a module mask that declares its content sealed.");
        }

        var recipientId = parent.PersonalRootOwnerId ?? callerId;
        var displayName = await dbContext.Users.AsNoTracking()
            .Where(u => u.Id == recipientId).Select(u => u.DisplayName).SingleOrDefaultAsync(cancellationToken)
            ?? string.Empty;
        var (certificates, _) = await readerCertificates.ForUserAsync(recipientId, cancellationToken);
        return new OfflineSealAudienceResource
        {
            Kind = isSealedDocument ? "proposed-sealed-document" : "proposed-sealed-module-document",
            IsPersonal = parent.PersonalRootOwnerId is not null,
            Recipients =
            [
                new ContentAudienceRecipient
                {
                    UserId = recipientId,
                    DisplayName = displayName,
                    IsManager = parent.PersonalRootOwnerId is null,
                    CertificatePems = [.. certificates],
                },
            ],
            Links = [new Link("self", $"/api/offline-sync/seal-audience?parentId={parentId}&maskId={maskId}", "GET")],
        };
    }
}

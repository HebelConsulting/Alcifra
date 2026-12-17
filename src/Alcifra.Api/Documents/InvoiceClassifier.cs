using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Api.Controllers;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>
/// The electronic invoice classifies itself (#2810, ADR 1168): an uploaded ZUGFeRD/Factur-X PDF or bare XRechnung
/// XML is detected on finalisation, wears the well-known e-invoice mask (only while the document is unclassified —
/// never over a mask a person set), and the mask's fields are REFRESHED from the invoice's own content on every
/// finalised version.
/// </summary>
/// <remarks>
/// A sibling of <see cref="CalendarContactClassifier"/>, for the same reason: the finalizer is at the size the
/// standing rule guards, and classification-with-extraction is its own responsibility. Parsing is best-effort —
/// a malformed or absent XML warns and leaves the document exactly as it was; it never fails a filing.
/// </remarks>
public sealed class InvoiceClassifier(
    AlcifraDbContext dbContext,
    IObjectStorageClient objectStorageClient,
    IAuditRecorder audit,
    ILogger<InvoiceClassifier> logger)
{
    /// <summary>Whether this classifier looks at the extension at all (lower-case, as the finalizer derives it).</summary>
    public static bool Handles(string extension) => extension is ".pdf" or ".xml";

    /// <summary>The e-invoice mask's fields the refresh owns (the keys of <see cref="ValuesOf"/>).</summary>
    public static IReadOnlySet<string> OwnedFields { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        WellKnownMaskIds.InvoiceFields.InvoiceNumber,
        WellKnownMaskIds.InvoiceFields.IssueDate,
        WellKnownMaskIds.InvoiceFields.DueDate,
        WellKnownMaskIds.InvoiceFields.Seller,
        WellKnownMaskIds.InvoiceFields.SellerVatId,
        WellKnownMaskIds.InvoiceFields.Buyer,
        WellKnownMaskIds.InvoiceFields.BuyerVatId,
        WellKnownMaskIds.InvoiceFields.Currency,
        WellKnownMaskIds.InvoiceFields.NetTotal,
        WellKnownMaskIds.InvoiceFields.TaxTotal,
        WellKnownMaskIds.InvoiceFields.GrossTotal,
        WellKnownMaskIds.InvoiceFields.PaymentReference,
        WellKnownMaskIds.InvoiceFields.DocumentType,
        WellKnownMaskIds.InvoiceFields.PrecedingInvoice,
        WellKnownMaskIds.InvoiceFields.SellerTaxNumber,
        WellKnownMaskIds.InvoiceFields.BuyerTaxNumber,
        WellKnownMaskIds.InvoiceFields.TaxGroups,
    };

    /// <summary>
    /// A version of a document under a GENERIC mask: detect an invoice and, when found, give the document the
    /// e-invoice mask and fill its fields. Returns true when classified.
    /// </summary>
    public async Task<bool> TryClassifyAsync(Document document, DocumentVersion version, CancellationToken cancellationToken)
    {
        if (await ExtractAsync(document, version, cancellationToken) is not { } extracted)
        {
            return false;
        }

        await ApplyAsync(document, extracted, refresh: false, cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentMaskAssigned, "Document", document.Id, document.Name,
            "Electronic invoice detected; mask assigned and fields filled from its content.",
            tenantId: document.TenantId, cancellationToken: cancellationToken);
        return true;
    }

    /// <summary>
    /// A version of a document ALREADY wearing the e-invoice mask: refresh the fields from its content (owner
    /// decision 2026-12-14: every finalised version refreshes; a manual correction lasts until the next version).
    /// </summary>
    public async Task TryRefreshAsync(Document document, DocumentVersion version, CancellationToken cancellationToken)
    {
        if (!await IsInvoiceMaskAsync(document, cancellationToken))
        {
            return;
        }

        if (await ExtractAsync(document, version, cancellationToken) is not { } extracted)
        {
            logger.LogWarning(
                "Invoice refresh: {DocumentId} wears the e-invoice mask but its new version holds no readable invoice; the fields stay as they were",
                document.Id);
            return;
        }

        await ApplyAsync(document, extracted, refresh: true, cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentIndexDataUpdated, "Document", document.Id, document.Name,
            "Invoice fields refreshed from the new version's content.",
            tenantId: document.TenantId, cancellationToken: cancellationToken);
    }

    private async Task<ExtractedEInvoice?> ExtractAsync(Document document, DocumentVersion version, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(version.ObjectKey).ToLowerInvariant();
        if (!Handles(extension))
        {
            return null;
        }

        try
        {
            await using var content = await objectStorageClient.GetObjectAsync(version.ObjectKey, cancellationToken);
            var extracted = await EInvoiceExtractor.ExtractAsync(content, extension, cancellationToken);
            if (extracted is null)
            {
                // Not an invoice is the ordinary case for a PDF; Debug, and no warning (ADR 0626's levels).
                logger.LogDebug("Invoice classification: {DocumentId} is not a readable e-invoice", document.Id);
            }

            return extracted;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Invoice classification: {DocumentId}'s content could not be read; filed without classification", document.Id);
            return null;
        }
    }

    private async Task<bool> IsInvoiceMaskAsync(Document document, CancellationToken cancellationToken)
    {
        if (document.MaskVersionId == Guid.Empty)
        {
            return false;
        }

        var maskId = await dbContext.MaskVersions
            .Where(v => v.Id == document.MaskVersionId)
            .Select(v => (Guid?)v.MaskId)
            .FirstOrDefaultAsync(cancellationToken);
        return maskId == WellKnownMaskIds.EInvoice;
    }

    private async Task ApplyAsync(Document document, ExtractedEInvoice extracted, bool refresh, CancellationToken cancellationToken)
    {
        var maskVersionId = refresh
            ? document.MaskVersionId
            : await dbContext.MaskVersions
                .Where(v => v.MaskId == WellKnownMaskIds.EInvoice && v.IsCurrent)
                .Select(v => v.Id)
                .SingleAsync(cancellationToken);

        var fieldIds = await dbContext.FieldDefinitions
            .Where(f => f.MaskVersionId == maskVersionId)
            .Select(f => new { f.Name, f.Id })
            .ToDictionaryAsync(f => f.Name, f => f.Id, cancellationToken);

        // The refresh REPLACES everything the extractor owns — every field in ValuesOf, whatever the new
        // version carried: a value the new version no longer holds is removed rather than left stale (the
        // e-mail refresh's #1466 lesson), and a person's edit is overwritten — the policy the badge warns
        // about (ADR 1169).
        var produced = ValuesOf(extracted);
        if (refresh)
        {
            var owned = produced
                .Where(kv => fieldIds.ContainsKey(kv.Key))
                .Select(kv => fieldIds[kv.Key])
                .ToList();
            var existing = await dbContext.FieldValues
                .Where(v => v.DocumentId == document.Id && owned.Contains(v.FieldDefinitionId))
                .ToListAsync(cancellationToken);
            dbContext.FieldValues.RemoveRange(existing);
        }

        foreach (var (name, value) in produced)
        {
            if (value is null || !fieldIds.TryGetValue(name, out var fieldDefinitionId))
            {
                continue;
            }

            dbContext.FieldValues.Add(new FieldValue
            {
                Id = Guid.NewGuid(),
                TenantId = document.TenantId,
                DocumentId = document.Id,
                FieldDefinitionId = fieldDefinitionId,
                Value = value,
                SetByMachine = true, // read from the invoice's own content (ADR 1169)
            });
        }

        document.MaskVersionId = maskVersionId;
        // Every save here assigns a mask, so it takes the translating save (#665): a refusal must reach the
        // filer as a sentence about the LOCATION, never a bare 500.
        await dbContext.SaveTranslatingContainmentAsync(cancellationToken);
    }

    // Generated from the typed ExtractedTaxGroup list by System.Text.Json (ADR 1114) — never built as text.
    private static readonly JsonSerializerOptions TaxGroupJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The field values this invoice carries, by the mask's field names; null means "not in the XML". The one mapping:
    /// the refresh writes it and <see cref="IndexDataWriter"/> compares a saved value with it to tell "extracted"
    /// from "edited" (ADR 1169, #2817).
    /// </summary>
    public static Dictionary<string, string?> ValuesOf(ExtractedEInvoice invoice) => new(StringComparer.Ordinal)
    {
        [WellKnownMaskIds.InvoiceFields.InvoiceNumber] = invoice.InvoiceNumber,
        [WellKnownMaskIds.InvoiceFields.IssueDate] = invoice.IssueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        [WellKnownMaskIds.InvoiceFields.DueDate] = invoice.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        [WellKnownMaskIds.InvoiceFields.Seller] = invoice.Seller,
        [WellKnownMaskIds.InvoiceFields.SellerVatId] = invoice.SellerVatId,
        [WellKnownMaskIds.InvoiceFields.Buyer] = invoice.Buyer,
        [WellKnownMaskIds.InvoiceFields.BuyerVatId] = invoice.BuyerVatId,
        [WellKnownMaskIds.InvoiceFields.Currency] = invoice.Currency,
        [WellKnownMaskIds.InvoiceFields.NetTotal] = invoice.NetTotal?.ToString(CultureInfo.InvariantCulture),
        [WellKnownMaskIds.InvoiceFields.TaxTotal] = invoice.TaxTotal?.ToString(CultureInfo.InvariantCulture),
        [WellKnownMaskIds.InvoiceFields.GrossTotal] = invoice.GrossTotal?.ToString(CultureInfo.InvariantCulture),
        [WellKnownMaskIds.InvoiceFields.PaymentReference] = invoice.PaymentReference,
        [WellKnownMaskIds.InvoiceFields.DocumentType] = invoice.DocumentTypeCode,
        [WellKnownMaskIds.InvoiceFields.PrecedingInvoice] = invoice.PrecedingInvoice,
        [WellKnownMaskIds.InvoiceFields.SellerTaxNumber] = invoice.SellerTaxNumber,
        [WellKnownMaskIds.InvoiceFields.BuyerTaxNumber] = invoice.BuyerTaxNumber,
        [WellKnownMaskIds.InvoiceFields.TaxGroups] = invoice.TaxGroups is { Count: > 0 } groups
            ? JsonSerializer.Serialize(groups, TaxGroupJson)
            : null,
    };
}

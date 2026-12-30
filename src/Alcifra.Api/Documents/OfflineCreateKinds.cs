using Alcifra.Domain.Masks;

namespace Alcifra.Api.Documents;

/// <summary>One field of a mask a folder admits, as an offline export carries it for the New form (ADR 1230, mobile #532).</summary>
internal sealed record OfflineCreateKindField(
    Guid Id, string Name, string DataType, bool IsRequired, bool IsList, bool RequiresMailRouting, bool ClassifierOwned,
    string? FormatPattern, int? MaxTextLength, string? MinValue, string? MaxValue);

/// <summary>One kind of child an offline copy may create in a folder, with the mask fields its form asks for.</summary>
internal sealed record OfflineCreateKind(
    Guid MaskId, Guid? MaskVersionId, string Name, bool Folder, string Prompt, string? FolderMask, string? Icon,
    IReadOnlyList<string> RequiredFields, IReadOnlyList<OfflineCreateKindField> Fields);

/// <summary>The create kinds one folder admits: written to <c>sync/create-kinds.jsonl</c> of an offline export.</summary>
internal sealed record OfflineCreateKindRow(Guid DocumentId, IReadOnlyList<OfflineCreateKind> Kinds)
{
    internal static OfflineCreateKindField Field(FieldDefinition field, Guid maskId) => new(
        field.Id,
        field.Name,
        field.DataType.ToString(),
        field.IsRequired,
        field.IsList,
        RequiresMailRouting: maskId == WellKnownMaskIds.Mailbox && field.Name == Alcifra.Infrastructure.Masks.WellKnownMaskSeeder.MailboxAddressesFieldName,
        ClassifierOwned: WellKnownMaskIds.ClassifierOwnedFields.TryGetValue(maskId, out var owned) && owned.Contains(field.Name),
        field.FormatPattern,
        field.MaxTextLength,
        field.MinValue,
        field.MaxValue);
}

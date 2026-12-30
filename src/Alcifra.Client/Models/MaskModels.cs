using Alcifra.Client.Hypermedia;
using Alcifra.Client.Services;

namespace Alcifra.Client.Models;

/// <summary>A mask the caller may assign, as offered by the mask picker.</summary>
/// <remarks>
/// <para>
/// Shared because two surfaces edit index data against a mask: the Repositories index-data pane, and the Intray
/// staging form that fills a draft before a file is filed. One shape read two ways is what drifts (ADR 0558).
/// </para>
/// <para>
/// Named <c>MaskSummary</c>, not <c>MaskOption</c>: MudBlazor is imported globally and ships its own
/// <c>MaskOption</c>, so the obvious name is ambiguous in every file. It was fine as a private nested type and
/// became a compile error the moment it was promoted — the rename keeps it usable without a qualifier.
/// </para>
/// </remarks>
public record MaskSummary(Guid Id, string Name, bool IsFreelyAssignable = true)
{
    /// <summary>The row's advertised addresses — its <c>self</c> is where the mask's field definitions live,
    /// so a picker choice is followed rather than rebuilt from the id (ADR 0543, #416).</summary>
    public List<LinkResponse> Links { get; init; } = [];
}

/// <summary>The masks available to the current tenant.</summary>
public record MaskListResponse
{
    public List<MaskSummary> Masks { get; set; } = [];
}

/// <summary>The field definitions of one mask version, used to build the edit form.</summary>
public record MaskFieldsResponse
{
    public List<MaskFieldInfo> Fields { get; set; } = [];
}

/// <summary>One index-field definition: what to label it, how to edit it, and whether it must be filled.</summary>
public record MaskFieldInfo
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Text / Number / Date / DateTime / Boolean / SingleSelect / MultiSelect / EmailAddress.</summary>
    public string DataType { get; set; } = "Text";

    public bool IsRequired { get; set; }

    /// <summary>Whether the field holds many values rather than one (#703) — orthogonal to
    /// <see cref="DataType"/>, and decided by the server rather than inferred from the type.</summary>
    public bool IsList { get; set; }

    /// <summary>Whether writing this field needs the manage-mail-routing right (#703). Sent by the server —
    /// deriving "which field is the gated one" per client is the shape #671 forbids.</summary>
    public bool RequiresMailRouting { get; set; }

    /// <summary>Whether the CLASSIFIER owns this field's value (ADRs 0743/0744) — the lockstep projection
    /// of the stored .ics/.vcf; the metadata PUT refuses a change, so the editor must not offer one.</summary>
    public bool ClassifierOwned { get; set; }

    /// <summary>Its advertised addresses — <c>values</c> when the server offers suggestions (#1127), <c>targets</c> for a
    /// reference field naming the masks it accepts (#2214).</summary>
    public List<LinkResponse>? Links { get; set; }

    /// <summary>The masks a reference field accepts (#2214, ADR 1068); empty where any document will do.</summary>
    public List<AcceptedMaskInfo> AcceptedMasks { get; set; } = [];

    /// <summary>What a valid value looks like, localized by the server (ABI 2.10, core ADR 1199); null when none.</summary>
    public string? ValidationHint { get; set; }
}

/// <summary>A mask a reference field accepts, as the server named it.</summary>
public record AcceptedMaskInfo
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>One document a reference field's picker offers: its name, and its picture's address once read (#2214).</summary>
public sealed class ReferenceChoice
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    /// <summary>Where its picture is read from: its versions, or its own address where only that is known.</summary>
    public string? VersionsHref { get; init; }

    public string? DocumentHref { get; init; }

    /// <summary>The picture's address (a presigned preview, which an image element loads as it is), or null.</summary>
    public string? PictureUrl { get; set; }

    public override string ToString() => Name;
}

/// <summary>An OCR language the tenant offers, for the per-item language picker.</summary>
public record OcrLanguageOption(string Code, string DisplayName);

/// <summary>The OCR languages available to choose from.</summary>
public record OcrCatalogResponse
{
    public List<OcrLanguageOption> Languages { get; set; } = [];
}

/// <summary>
/// One editable index field in a mask edit form — type-aware, mirroring the desktop's
/// <c>MaskFieldEditViewModel</c> (ADRs 0273/0276/0278).
/// </summary>
/// <remarks>
/// A mutable class rather than a record because the form binds its inputs straight to these properties and edits
/// a field in place. The <c>Is*</c> flags exist so the markup picks an editor without re-parsing
/// <see cref="DataType"/> at every use, and <see cref="ToValues"/> is the single place that turns whichever
/// editor was used back into the wire shape.
/// </remarks>
public sealed class EditField
{
    public Guid FieldDefinitionId { get; init; }

    public string Label { get; init; } = string.Empty;

    /// <summary>What a person reads beside the editor — <see cref="Label"/> with a well-known name translated (ADR 0891).
    /// <see cref="Label"/> stays the stored name, because proposals are keyed on it.</summary>
    public string DisplayLabel { get; init; } = string.Empty;

    public string DataType { get; init; } = "Text";

    public bool Required { get; init; }

    /// <summary>Whether this field holds many values (#703).</summary>
    public bool IsList { get; init; }

    /// <summary>The caller may see this field but not change it (#703) — a Mailbox's address list for a
    /// caller without the routing right. Rendered read-only, so the refusal happens here instead of on save.</summary>
    public bool Locked { get; init; }

    /// <summary>
    /// The address of the values already filed under this field, when the server offers them (#1127).
    /// </summary>
    /// <remarks>Absent means "no suggestions here" — the editor stays a plain text box (ADR 0543).</remarks>
    public string? ValuesHref { get; init; }

    /// <summary>Where an active module's vocabulary for this field answers (core #2288); null for the ordinary field.</summary>
    public string? VocabularyHref { get; init; }

    /// <summary>What a valid value looks like, localized by the server (ABI 2.10, core ADR 1199); null when none.</summary>
    public string? ValidationHint { get; init; }

    // ---- A reference field's picker (#2214, ADR 1068): the desktop's MaskFieldEditViewModel is its twin ----

    /// <summary>The address of the picker's candidates, where the field names the masks it accepts.</summary>
    public string? TargetsHref { get; init; }

    /// <summary>The masks the field accepts; "From a file" is offered only where there is exactly one.</summary>
    public List<AcceptedMaskInfo> AcceptedMasks { get; init; } = [];

    /// <summary>Whether this field is picked: a single reference field with a candidates address, not locked.</summary>
    public bool IsReferencePicker => DataType == "DocumentReference" && TargetsHref is not null && Editor == Alcifra.Presentation.IndexFieldEditor.Text;

    /// <summary>The address a picked file is filed into (the item's folder), asked when it is needed; assigned by the builder,
    /// null where there is nowhere to file.</summary>
    public Func<Task<string?>>? FolderChildren { get; set; }

    /// <summary>Whether "From a file" is offered: one accepted mask, and somewhere to file it.</summary>
    public bool OffersFile => IsReferencePicker && AcceptedMasks.Count == 1 && FolderChildren is not null;

    /// <summary>The document the field points at, with its picture once read.</summary>
    public ReferenceChoice? Chosen { get; private set; }

    /// <summary>Why the last "From a file" filed nothing, shown beside the field.</summary>
    public string? FileProblem { get; set; }

    /// <summary>Picks <paramref name="choice"/>: the field stores its id; the name and picture are what a person sees.</summary>
    public void Choose(ReferenceChoice? choice)
    {
        Chosen = choice;
        if (choice is not null)
        {
            TextValue = choice.Id.ToString();
        }
    }

    public string TextValue { get; set; } = string.Empty;

    public DateTime? DateValue { get; set; }

    public TimeSpan? TimeValue { get; set; }

    public bool BoolValue { get; set; }

    /// <summary>The stored wire values, kept verbatim so a LOCKED field round-trips unchanged: the pane
    /// shows a readable rendering, but the full-replacement PUT must echo exactly what the server holds —
    /// the classifier-owned guard refuses anything else.</summary>
    private List<string> _originalValues = [];

    /// <summary>Which editor this field gets: the one shared rule (<see cref="Alcifra.Presentation.IndexFieldEdit"/>),
    /// which the desktop and the phone ask too, so the clients cannot answer it differently.</summary>
    public Alcifra.Presentation.IndexFieldEditor Editor => Alcifra.Presentation.IndexFieldEdit.EditorFor(DataType, IsList, Locked);

    // The field's TYPE, kept as it was: a list of dates is still a Date field, whose editor is nonetheless the list.
    public bool IsDate => DataType == "Date" && !Locked;

    /// <summary>A moment, not a day (#660): its editor is a date picker AND a time picker.</summary>
    public bool IsDateTime => DataType == "DateTime" && !Locked;

    public bool IsBoolean => DataType == "Boolean" && !Locked;
    public bool IsToggle => Editor == Alcifra.Presentation.IndexFieldEditor.Toggle;

    /// <summary>Whether this field is edited as a LIST, a multi-line box with one value per line (#703).</summary>
    public bool IsMultiLine => Editor == Alcifra.Presentation.IndexFieldEditor.Lines;

    public bool IsSingleLine => Editor is Alcifra.Presentation.IndexFieldEditor.ReadOnly or Alcifra.Presentation.IndexFieldEditor.Text;

    public static EditField Create(MaskFieldInfo f, List<string> values, bool mayRouteMail = true)
    {
        // Read-only either for THIS caller (mail routing, #703) or for EVERY caller (the classifier owns
        // the value — Start/End/UIDs, ADRs 0743/0744; the real write path is the content editor).
        var field = new EditField
        {
            FieldDefinitionId = f.Id,
            Label = f.IsRequired ? $"{f.Name} *" : f.Name,
            DisplayLabel = f.IsRequired ? $"{Alcifra.Localization.WellKnownLabels.For(f.Name)} *" : Alcifra.Localization.WellKnownLabels.For(f.Name),
            DataType = f.DataType,
            Required = f.IsRequired,
            IsList = f.IsList,
            Locked = Alcifra.Presentation.IndexFieldEdit.IsLocked(f.RequiresMailRouting, mayRouteMail, f.ClassifierOwned),
            // Followed, never composed (ADR 0543): absent means the server offers nothing to complete from.
            ValuesHref = Hypermedia.Links.Href(f.Links, "values"),
            VocabularyHref = Hypermedia.Links.Href(f.Links, "vocabulary"),
            TargetsHref = Hypermedia.Links.Href(f.Links, "targets"),
            AcceptedMasks = f.AcceptedMasks,
            ValidationHint = f.ValidationHint,
        };
        field._originalValues = [.. values];
        var loaded = Alcifra.Presentation.IndexFieldEdit.Load(field.Editor, f.DataType, values, SessionTimeZone.Current, f.Name);
        (field.TextValue, field.DateValue, field.TimeValue, field.BoolValue) = (loaded.Text, loaded.Date, loaded.Time, loaded.Flag);
        return field;
    }

    public List<string> ToValues() =>
        [.. Alcifra.Presentation.IndexFieldEdit.Store(Editor, new(TextValue, DateValue, TimeValue, BoolValue), _originalValues, SessionTimeZone.Current)];
}

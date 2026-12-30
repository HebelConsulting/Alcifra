using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Alcifra.DesktopClient.Services;

namespace Alcifra.DesktopClient.ViewModels;

// A row in the index-data pane: a field name and its (joined) value(s).
public sealed partial class IndexFieldViewModel
{
    public required string FieldName { get; init; }

    /// <summary>The field's name as a person reads it — a well-known one translated (ADR 0891).</summary>
    public string DisplayName => Alcifra.Localization.WellKnownLabels.For(FieldName);

    public required string Values { get; init; }

    /// <summary>Per-value provenance (ADR 1169), index-aligned with the served values: "extracted" (the core
    /// read it from the document), "edited" (a person wrote it), null (nothing can say).</summary>
    public IReadOnlyList<string?> Origins { get; init; } = [];

    /// <summary>True when the plain text row draws a badge per value (ADR 1169) — at least one value carries
    /// provenance. The other renderings keep their own shape: there the value IS the control (a link, a
    /// target, a toggle), and an icon beside it would read as part of it.</summary>
    public bool HasOrigins => ShowPlainText && Origins.Any(o => o is not null);

    /// <summary>Whether the joined text row renders — false when the same values are drawn one per row with
    /// their badges instead.</summary>
    public bool ShowJoinedText => ShowPlainText && !HasOrigins;

    /// <summary>The plain-text values drawn one per row with their provenance badge (ADR 1169).</summary>
    public IReadOnlyList<IndexValueOriginViewModel> ValueOrigins { get; init; } = [];

    /// <summary>A Url-typed field renders its values as LINKS that open the OS browser (ADR 0763) — the
    /// affordance the flight-planning DABS "Official source" field was waiting for. Everything else keeps
    /// the plain text row.</summary>
    public bool IsUrl { get; init; }

    /// <summary>The individual values, for the link template (the joined <see cref="Values"/> string cannot
    /// be clicked apart).</summary>
    public IReadOnlyList<string> UrlValues { get; init; } = [];

    /// <summary>A DocumentReference-typed field names other documents (ADR 0773) and renders them as
    /// openable rows — the workbench reveals the target, rather than the OS opening anything.</summary>
    public bool IsDocumentReference { get; init; }

    /// <summary>Whether the plain joined-text row is the right rendering — false for every type that draws
    /// its own. Stated once here rather than as a negation per type in the template, because a template that
    /// hides on <c>!IsUrl</c> alone silently prints raw GUIDs the day a second special type arrives.</summary>
    public bool ShowPlainText => !IsUrl && !IsDocumentReference && !IsToggle;

    /// <summary>A Toggle field draws its slider here too, locked: reading is not editing (ADR 1047).</summary>
    public bool IsToggle { get; init; }

    /// <summary>The slider's position; an unset field is disabled.</summary>
    public bool ToggleOn { get; init; }

    /// <summary>The resolved targets, for the reference template. Server-resolved, so a target the caller
    /// may not open arrives already stripped of its name and address.</summary>
    public IReadOnlyList<IndexFieldTargetViewModel> Targets { get; init; } = [];

    /// <summary>How to reveal a target in the workbench. Null where the pane showing this field cannot
    /// navigate — the check-out tab has no tree to reveal into — which the template honours by leaving the
    /// row as plain text rather than offering a link that would do nothing.</summary>
    public Func<Guid, Task>? OpenDocument { get; init; }

    [RelayCommand]
    private async Task OpenTarget(IndexFieldTargetViewModel? target)
    {
        if (target is { CanOpen: true } && OpenDocument is { } open)
        {
            await open(target.Id);
        }
    }

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        // Only what the field's own validation admits (absolute http/https, core ADR 0755) — and re-checked
        // here, because a link that shells out is a link worth double-checking. The shared rule (#1949).
        if (Alcifra.Presentation.WebLinks.Absolute(url) is { } uri)
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        }
    }

    /// <summary>The read row for a served field group, with type-aware rendering.</summary>
    /// <remarks>
    /// One factory for every tab that shows index data, because the rendering rule is easy to get wrong in
    /// one copy and invisible when you do: a DateTime value is a WIRE instant
    /// (<c>2026-09-04T12:30:00+00:00</c>), and shown raw it reads as a date with debris — the pane bug the
    /// owner reported. Rendered as the local wall clock via the shared Presentation arithmetic.
    /// </remarks>
    /// <param name="openDocument">How to reveal a DocumentReference target, or null where this pane cannot
    /// navigate. REQUIRED rather than settable, so the compiler enumerates the call sites: a forgotten
    /// callback disables a visible link, and #854's lesson is that nothing else enumerates them for you.</param>
    public static IndexFieldViewModel From(Alcifra.ApiClient.DocumentsClient.IndexField field, Func<Guid, Task>? openDocument)
    {
        var displays = Displays(field);
        return new()
        {
            FieldName = field.FieldName,
            Values = string.Join(", ", displays),
            Origins = field.Origins,
            ValueOrigins = field.Origins.Any(o => o is not null)
                ? displays.Select((value, index) =>
                    new IndexValueOriginViewModel(
                        value,
                        index < field.Origins.Count ? field.Origins[index] : null,
                        Alcifra.Presentation.IndexOrigins.MachineValueAt(field.MachineValues, index) is { } machine
                            ? Alcifra.Presentation.IndexFieldDisplay.Format(field.FieldName, field.DataType, machine, SessionTimeZone.Current)
                            : null)).ToList()
                : [],
            IsToggle = field.DataType == "Toggle",
            ToggleOn = field.DataType == "Toggle" && field.Values.Contains("true"),
            IsUrl = field.DataType == "Url",
            UrlValues = field.DataType == "Url" ? field.Values : [],
            IsDocumentReference = field.DataType == "DocumentReference",
            Targets = field.DataType == "DocumentReference"
                // Openable means BOTH halves: the server advertised the address, and this pane can navigate. A
                // link drawn on the first alone would be an affordance that does nothing when clicked.
                ? field.Targets.Select(t => new IndexFieldTargetViewModel(t, openDocument is not null)).ToList()
                : [],
            OpenDocument = openDocument,
        };
    }

    /// <summary>The values as the pane SHOWS them — the shared index-field rule (<see cref="Alcifra.Presentation.IndexFieldDisplay"/>),
    /// so a DateTime is a local wall clock, a byte-sized Number reads through the file-size ladder, and the joined
    /// row and the badged rows cannot disagree.</summary>
    private static List<string> Displays(Alcifra.ApiClient.DocumentsClient.IndexField field) =>
        field.Values.Select(v =>
            Alcifra.Presentation.IndexFieldDisplay.Format(field.FieldName, field.DataType, v, SessionTimeZone.Current)).ToList();
}

/// <summary>One value of a plain-text field, drawn with its provenance badge (ADR 1169): a green check where
/// the core read it from the document (a new version will REFRESH it), an orange exclamation where a person
/// edited it (a new version will OVERWRITE it — the warning exists because the refresh replaces edits
/// silently). A value nothing can say of shows its text alone.</summary>
public sealed class IndexValueOriginViewModel(string display, string? origin, string? machineValue = null)
{
    public string Display { get; } = display;

    public bool IsExtracted { get; } = origin == Alcifra.Presentation.IndexOrigins.Extracted;

    public bool IsEdited { get; } = origin == Alcifra.Presentation.IndexOrigins.Edited;

    /// <summary>Whether any badge is drawn for this value.</summary>
    public bool HasOrigin => IsExtracted || IsEdited;

    /// <summary>The badge's explanation — the same strings the web client shows; an edited value names the
    /// extractor's reading beside it (ADR 1183) as what a new version will overwrite the edit with.</summary>
    public string Tooltip { get; } = origin switch
    {
        Alcifra.Presentation.IndexOrigins.Extracted => Alcifra.Localization.Strings.Get("IdxOriginExtracted"),
        Alcifra.Presentation.IndexOrigins.Edited => string.IsNullOrEmpty(machineValue)
            ? Alcifra.Localization.Strings.Get("IdxOriginEdited")
            : string.Format(Alcifra.Localization.Strings.Get("IdxOriginEditedWithValue"), machineValue),
        _ => string.Empty,
    };
}

/// <summary>One target row of a DocumentReference field.</summary>
/// <remarks>
/// The unavailable case is drawn from the SERVER's answer, not re-derived here: no name and no address means
/// the reader may not open it (ADR 0543), and the id it still carries is not something to show a person.
/// </remarks>
public sealed class IndexFieldTargetViewModel(Alcifra.ApiClient.DocumentsClient.IndexFieldTarget target, bool paneCanNavigate)
{
    public Guid Id { get; } = target.Id;

    public bool CanOpen { get; } = target.CanOpen && paneCanNavigate;

    /// <summary>The name where the server gave one, the unavailable text where it did not. Note this reads
    /// the SERVER's answer (<c>target.CanOpen</c>), not <see cref="CanOpen"/>: a pane that cannot navigate
    /// still shows the name it was given — it just does not offer to open it.</summary>
    public string Display { get; } = target.CanOpen && target.Name is { Length: > 0 }
        ? target.Name
        : Alcifra.Localization.Strings.Get("IdxTargetUnavailable");
}

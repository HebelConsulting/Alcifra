using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MudBlazor;
using Alcifra.Client.Dialogs;
using Alcifra.Client.Models;
using Alcifra.Localization;

namespace Alcifra.Client.Services;

// The document-creating half of DocumentActions, split out below the 1000-line ceiling. Each create returns the
// new listing row the server's response carries (ADR 1280) so the shell can insert it without re-listing.
public sealed partial class DocumentActions
{
    /// <summary>
    /// Creates a section, or a note, inside a notebook (#564). Both post to an address the ROW advertised, so
    /// a row that offers neither rel simply cannot reach them — which is why the menu gates on the same rels
    /// rather than on a mask name the client would have to interpret.
    /// </summary>
    public async Task<RowMutation> CreateSectionAsync(BrowseNode node)
    {
        if (BrowseService.HrefOf(node, "sections") is not { } href)
        {
            return new RowMutation(false);
        }

        var parameters = new DialogParameters<RenameDialog> { { x => x.ConfirmLabelKey, "Create" } };
        var dialog = await dialogs.ShowAsync<RenameDialog>(Strings.Get("MwNewSection"), parameters);
        return await dialog.Result is { Canceled: false, Data: string name } && !string.IsNullOrWhiteSpace(name)
            ? await PostCreateAsync(node, href, new { name }, "StErrCreateSection", "StCreatedSection", name)
            : new RowMutation(false);
    }

    public async Task<RowMutation> CreateNoteAsync(BrowseNode node)
    {
        if (BrowseService.HrefOf(node, "notes") is not { } href)
        {
            return new RowMutation(false);
        }

        var dialog = await dialogs.ShowAsync<NewNoteDialog>(Strings.Get("MwNewNote"));
        return await dialog.Result is { Canceled: false, Data: NewNoteDialog.NewNote note }
            ? await PostCreateAsync(node, href, new { title = note.Title, body = note.Body }, "StErrCreateNote", "StCreatedNote", note.Title)
            : new RowMutation(false);
    }

    /// <summary>
    /// Creates whichever kind of child the folder OFFERED, at the address the offer carried (#673).
    /// </summary>
    /// <remarks>
    /// The label, the address and — since a client cannot know the mask — WHICH QUESTION TO ASK all come from
    /// the entry the server sent, so there is no case per family here and a mask nobody hardcoded still works.
    /// The dialog is the only per-kind thing left: a note needs a title and a body, a folder needs a name, and
    /// no table can supply that. An unknown prompt asks for a name rather than doing nothing — a typed folder
    /// somebody authored is exactly what this is heading towards.
    /// </remarks>
    public async Task<RowMutation> CreateAdmittedAsync(BrowseNode node, CreatableChild admitted)
    {
        if (admitted.Prompt == "note")
        {
            var noteDialog = await dialogs.ShowAsync<NewNoteDialog>(admitted.Name);
            return await noteDialog.Result is { Canceled: false, Data: NewNoteDialog.NewNote note }
                ? await PostCreateAsync(node, admitted.Href, new { title = note.Title, body = note.Body }, "StErrCreateNote", "StCreatedNote", note.Title)
                : new RowMutation(false);
        }

        // A person and an event get the Contacts/Calendar tabs' OWN dialogs (#689) — reused, not reimplemented:
        // two forms for one object is how they come to disagree about which fields are required, and the tab
        // form is the one that has been through review. The folder is handed in as the single CreateTarget, so
        // the dialog's collection picker hides itself (it only draws above one) and the entry's advertised href
        // is what the create posts to.
        //
        // Nothing is created until Save. The endpoints take the whole resource, so a cancelled dialog leaves
        // NOTHING behind — no "New contact" stub, and no window in which a CardDAV client syncs a copy of one.
        if (admitted.Prompt is "contact" or "appointment")
        {
            return new RowMutation(await CreateStructuredAsync(node, admitted));
        }

        // A kind with REQUIRED fields gets its whole form (#2217, ADR 1067): a name alone would be refused for values it
        // had no way to send. NewItemCreation reads the definition the entry advertised, asks, and shapes the create.
        if (await newItems.RequiredFieldFormAsync(admitted) is { } fields)
        {
            var filled = await newItems.AskAsync(admitted, fields, admitted.NameValuesHref is { Length: > 0 } names
                ? (typed, cancellationToken) => NameSuggestionsAsync(names, admitted.NameValuesAreMultiple, typed, cancellationToken)
                : null);
            return filled is not null
                ? await PostCreateAsync(node, admitted.Href, filled.Payload, "StErrCreateFolder", "StCreatedFolder", filled.Name)
                : new RowMutation(false);
        }

        // Titled with the mask's own name, so the user is told which of the kinds on the menu they picked —
        // and so a tenant-authored folder mask reads correctly without a string of its own.
        var parameters = new DialogParameters<RenameDialog> { { x => x.ConfirmLabelKey, "Create" } };

        // The name completes as you type when the server said where from (ABI 0.21) — a weather folder is
        // called LSZH, and typing four letters from memory is how a folder ends up fetching nothing. The href
        // came from the row; the client appends only the QUERY, which is following rather than composing
        // (ADR 0557).
        if (admitted.NameValuesHref is { Length: > 0 } vocabulary)
        {
            parameters.Add(x => x.SuggestionSource, (typed, cancellationToken) =>
                NameSuggestionsAsync(vocabulary, admitted.NameValuesAreMultiple, typed, cancellationToken));
        }

        var dialog = await dialogs.ShowAsync<RenameDialog>(admitted.Name, parameters);
        if (await dialog.Result is not { Canceled: false, Data: string name } || string.IsNullOrWhiteSpace(name))
        {
            return new RowMutation(false);
        }

        // Both values came FROM the server on the row and go back unread — the vocabulary stays the server's
        // and this client keeps no copy of it (ADR 0543). maskId is sent for every entry because it is the
        // only one a tenant-authored mask has; folderMask rides along where the server supplied a slug, so
        // nothing depends on which of the two the endpoint prefers.
        object payload = admitted.FolderMask is { } folderMask
            ? new { name, folderMask, maskId = admitted.MaskId }
            : new { name, maskId = admitted.MaskId };
        return await PostCreateAsync(node, admitted.Href, payload, "StErrCreateFolder", "StCreatedFolder", name);
    }

    /// <summary>
    /// Opens the Contacts / Calendar tab's own dialog for a folder that admits one, and creates from the
    /// filled-in form (#689).
    /// </summary>
    /// <remarks>
    /// The two kinds differ only in which form and which dialog, so they share this body and each states its
    /// own difference at the call below rather than becoming a second copy that drifts. The strings are the
    /// tabs' — a contact created from the tree is the same event as one created from the Contacts tab, and
    /// telling the user otherwise would be describing the route rather than the outcome.
    /// </remarks>
    private async Task<bool> CreateStructuredAsync(BrowseNode node, CreatableChild admitted)
    {
        // The folder itself, as the one place this create can land. The dialog draws its collection picker only
        // above a single target, so handing it one both fixes the destination and removes the choice.
        var targets = new List<CreateTarget> { new(node.Id, node.DisplayName, admitted.Href) };

        object payload;
        string typed;
        string okKey;
        string errKey;

        if (admitted.Prompt == "contact")
        {
            var parameters = new DialogParameters
            {
                { nameof(ContactDialog.Form), new ContactCardForm() },
                { nameof(ContactDialog.Targets), targets },
            };

            var dialog = await dialogs.ShowAsync<ContactDialog>(admitted.Name, parameters);
            if (await dialog.Result is not { Canceled: false, Data: ContactDialog.Saved saved })
            {
                return false;
            }

            payload = saved.Form.ToPayload();
            // What the USER typed, for the message only. The server derives the filed name and may disambiguate
            // a sibling clash, so this is not something to match a row on later (ADR 0559) — it is the reply to
            // "did that work", and answering it with the words they just entered is what makes it useful.
            typed = Composed(saved.Form);
            (okKey, errKey) = ("StContactCreated", "StErrCreateContact");
        }
        else
        {
            var parameters = new DialogParameters
            {
                { nameof(AppointmentDialog.Form), AppointmentForm.ForCreate() },
                { nameof(AppointmentDialog.Targets), targets },
            };

            var dialog = await dialogs.ShowAsync<AppointmentDialog>(admitted.Name, parameters);
            if (await dialog.Result is not { Canceled: false, Data: AppointmentDialog.Saved saved })
            {
                return false;
            }

            payload = saved.Form.ToPayload();
            typed = saved.Form.Summary;
            (okKey, errKey) = ("StApptCreated", "StErrCreateAppt");
        }

        // The tabs' own two-argument messages — "Created '{0}' in {1}." — so the user is told WHERE it landed.
        // From a tree menu that matters more than it does on a tab, because the folder they aimed at is the
        // only thing that distinguished this create from the one on the Contacts tab.
        var response = await http.PostAsJsonAsync(admitted.Href, payload);
        if (!response.IsSuccessStatusCode)
        {
            snackbar.Add(string.Format(Strings.Get(errKey), string.Empty), Severity.Error);
            return false;
        }

        snackbar.Add(string.Format(Strings.Get(okKey), typed, node.Name), Severity.Success);
        return true;
    }

    /// <summary>The name a contact form reads as, for a message — given+family, else the organisation.</summary>
    /// <remarks>The same order the server derives one in, so the message does not contradict the filed name.</remarks>
    private static string Composed(ContactCardForm form) =>
        $"{form.GivenName} {form.FamilyName}".Trim() is { Length: > 0 } person ? person : form.Organization;

    // One body for all creates: they differ only in the address, the payload and the message. The successful
    // answer IS the new listing row (ADR 1280), converted to the pane's node shape so the caller can insert it
    // without re-listing the folder.
    private async Task<RowMutation> PostCreateAsync(BrowseNode parent, string href, object payload, string errKey, string okKey, string name)
    {
        var response = await http.PostAsJsonAsync(href, payload);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            snackbar.Add(string.Format(Strings.Get("StNameTaken"), name), Severity.Warning);
            return new RowMutation(false);
        }

        if (!response.IsSuccessStatusCode)
        {
            // The refusal by its code, in the reader's words (a required field left empty names the field, #2217).
            snackbar.Add(await ProblemWords.ForAsync(response) ?? Strings.Get(errKey), Severity.Error);
            return new RowMutation(false);
        }

        var row = await ReadRowAsync(response);
        snackbar.Add(string.Format(Strings.Get(okKey), name), Severity.Success);
        return new RowMutation(true, row is not null ? BrowseService.FromSummary(row, parent.RepositoryId) : null);
    }

    // A successful write's answer is its listing row (ADR 1280); null when the body carries none.
    private static async Task<DocumentSummary?> ReadRowAsync(HttpResponseMessage response)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<DocumentSummary>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Creates a plain folder from the ribbon's New folder action and returns the listing row it produced.</summary>
    public Task<RowMutation> CreatePlainFolderAsync(BrowseNode parent, string href, string name) =>
        PostCreateAsync(parent, href, new { name }, "StErrFolderCreate", "StCreatedFolder", name);
}

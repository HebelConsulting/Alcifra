using System.Net.Http.Json;
using Alcifra.Client.Hypermedia;
using MudBlazor;
using Alcifra.Localization;

namespace Alcifra.Client.Components.Tabs;

// The intray tab's row bookkeeping (ADR 1280): mapping returned listing rows, updating the list in place after
// a move or a page operation, and saving the staged mask. A partial of IntrayTab rather than more of
// IntrayTab.razor because that file sits just under the 1000-line ceiling.
public partial class IntrayTab
{
    // One listing row (ADR 1280), used by the listing and by every operation that returns a row.
    private static IntrayItem FromDto(IntrayItemDto i) => new(
        i.Name, i.Size, i.HasMask,
        Links.Href(i.Links, "download"), Links.Href(i.Links, "preview"),
        Links.Href(i.Links, "file"), Links.Href(i.Links, "self"),
        Links.Href(i.Links, "move"), Links.Href(i.Links, "mask"),
        // A null `pages` means the server offered no page operations for this row's format (ADR 0554).
        i.GroupId, i.GroupName, i.UserId, i.UserName, Links.Href(i.Links, "pages"), i.Signed);

    private bool IsVisibleInCurrentView(IntrayItem item) =>
        _intrayViewUserId is { } viewUser ? item.UserId == viewUser
        : item.GroupId is not null ? _intrayIncludeGroups
        : item.UserId is null;

    private void RefreshIntrayStatus() =>
        _intrayStatus = _intrayItems.Count == 0
            ? "Your intray is empty. Upload files to file them into a repository."
            : $"{_intrayItems.Count} item(s).";

    // A move's destination row (ADR 1280): the source leaves the list, and the destination joins it only when
    // the current view shows that intray. False when the row was absent, so the caller falls back to listing.
    private bool ApplyMovedItem(IntrayItem source, IntrayItemDto movedDto)
    {
        _intrayItems.Remove(source);
        _intrayChecked.Remove(source);
        if (_selectedIntrayItem == source)
        {
            _selectedIntrayItem = null;
            _preview?.Clear();
        }

        var moved = FromDto(movedDto);
        if (IsVisibleInCurrentView(moved))
        {
            _intrayItems.Insert(0, moved);
        }

        RefreshIntrayStatus();
        StateHasChanged();
        return true;
    }

    // The listing rows a page operation returned (ADR 1280): optionally replaces its source row, then inserts or
    // replaces each returned row instead of re-reading the whole intray.
    private Task ApplyRowsChangedAsync(IntrayRowsChanged change)
    {
        if (change.Replaced is { } replaced)
        {
            _intrayItems.Remove(replaced);
            _intrayChecked.Remove(replaced);
            if (_selectedIntrayItem == replaced)
            {
                _selectedIntrayItem = null;
                _preview?.Clear();
            }
        }

        foreach (var dto in change.Rows)
        {
            var row = FromDto(dto);
            if (!IsVisibleInCurrentView(row))
            {
                continue;
            }

            var existing = _intrayItems.FindIndex(i => i.Name == row.Name && i.GroupId == row.GroupId && i.UserId == row.UserId);
            if (existing >= 0)
            {
                _intrayItems[existing] = row;
            }
            else
            {
                _intrayItems.Insert(0, row);
            }
        }

        RefreshIntrayStatus();
        StateHasChanged();
        return Task.CompletedTask;
    }

    // Saves the staged Name/Document date/mask/index-data to the item's {name}.mask.json sidecar (ADR 0281).
    private async Task SaveIntrayMaskAsync()
    {
        if (_selectedIntrayItem is not { } item)
        {
            return;
        }

        _intrayStgBusy = true;
        try
        {
            var body = new
            {
                name = string.IsNullOrWhiteSpace(_intrayStgName) ? null : _intrayStgName.Trim(),
                documentDate = _intrayStgDate?.ToString("yyyy-MM-dd"),
                documentTime = string.IsNullOrWhiteSpace(_intrayStgTime) ? null : _intrayStgTime.Trim(),
                maskId = _intrayStgMaskId,
                fields = _intrayStgFields.Select(f => new { fieldDefinitionId = f.FieldDefinitionId, values = f.ToValues() }),
                ocrLanguages = _intrayStgScannable && _intrayStgOcrCodes.Count > 0 ? _intrayStgOcrCodes : null,
            };

            if (NotOffered(item.MaskHref)) { return; }

            var resp = await Http.PutAsJsonAsync(item.MaskHref, body);
            if (resp.IsSuccessStatusCode)
            {
                Snackbar.Add(Strings.Get("StMaskSaved"), Severity.Success);
                IntrayItemDto? saved = null;
                try
                {
                    saved = await resp.Content.ReadFromJsonAsync<IntrayItemDto>();
                }
                catch (Exception)
                {
                    // An older server answered 204; fall back to the listing below.
                }

                var selectedIndex = _intrayItems.IndexOf(item);
                if (saved is not null && selectedIndex >= 0)
                {
                    var fresh = FromDto(saved);
                    _intrayItems[selectedIndex] = fresh;
                    _selectedIntrayItem = fresh;
                    RefreshIntrayStatus();
                    await SelectIntrayItemAsync(fresh);
                }
                else
                {
                    var name = item.Name;
                    await LoadIntrayAsync();
                    var fresh = _intrayItems.FirstOrDefault(i => i.Name == name);
                    if (fresh is not null)
                    {
                        await SelectIntrayItemAsync(fresh);
                    }
                }
            }
            else
            {
                Snackbar.Add(Strings.Get("StErrMaskSave"), Severity.Error);
            }
        }
        finally
        {
            _intrayStgBusy = false;
        }
    }

}

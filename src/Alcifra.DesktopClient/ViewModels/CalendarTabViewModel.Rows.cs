using Alcifra.ApiClient;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

// Row handling of the Calendar tab (ADR 1280): turning a listing or create response into the tab's row,
// deciding whether a created row fits what is loaded, and creating an appointment from the form. A partial of
// CalendarTabViewModel because the main file sits at the 1000-line ceiling.
public sealed partial class CalendarTabViewModel
{
    // One listed row, from the entry the collection listing or the create response returned (ADR 1280).
    private static AppointmentRowViewModel RowOf(DavEntry entry, CalendarCollectionViewModel collection) => new()
    {
        Id = entry.Id,
        CollectionColor = collection.Color ?? "#8a8a8a",
        CollectionName = collection.DisplayName,
        CollectionId = collection.Collection.Id,
        CollectionKind = collection.Collection.CollectionKind,
        RecurrenceId = entry.RecurrenceId,
        Title = entry.Name,
        Start = entry.StartsAt,
        End = entry.EndsAt,
        Location = entry.Location ?? string.Empty,
        AllDay = entry.AllDay,
        IndexedDay = entry.Day,
        IndexedEndDay = entry.EndDay,
        Repeats = entry.Repeats,
        Links = entry.Links,
    };

    private static int CompareAppointment(AppointmentRowViewModel left, AppointmentRowViewModel right)
    {
        var byStart = (left.Start is null).CompareTo(right.Start is null);
        if (byStart != 0)
        {
            return byStart;
        }

        var byTime = Nullable.Compare(left.Start, right.Start);
        return byTime != 0
            ? byTime
            : StringComparer.CurrentCultureIgnoreCase.Compare(left.Title, right.Title);
    }

    // A repeating entry is expanded per day by the listing, so one returned row cannot stand for it; an entry
    // outside the loaded month range is not shown by this listing at all. Both go through the reload.
    private bool FitsLoadedWindow(DavEntry entry) =>
        !entry.Recurring
        && entry.Day is { } day
        && day >= Month.AddDays(-7)
        && day <= Month.AddMonths(1).AddDays(7);

    // Applies saved listing row(s) from a simple non-recurring edit that still lies in the loaded month range
    // (ADR 1280). Recurring/series/scoped edits, out-of-window moves and missing rows fall back to the reload.
    private bool TryApplySaved(IReadOnlyList<DavEntry> rows)
    {
        if (rows.Count != 1)
        {
            return false;
        }

        var entry = rows[0];
        if (entry.Recurring || entry.RecurrenceId is not null || !FitsLoadedWindow(entry))
        {
            return false;
        }

        var existing = Appointments.FirstOrDefault(a => a.Id == entry.Id);
        if (existing is null || existing.Recurring || existing.IsOccurrenceOfSeries)
        {
            return false;
        }

        var collection = Collections.FirstOrDefault(c => c.Collection.Id == existing.CollectionId);
        if (collection is null)
        {
            return false;
        }

        var updated = RowOf(entry, collection);
        var wasSelected = Selected?.Id == existing.Id;
        Appointments.Remove(existing);
        var index = 0;
        while (index < Appointments.Count && CompareAppointment(Appointments[index], updated) <= 0)
        {
            index++;
        }

        Appointments.Insert(index, updated);
        if (wasSelected)
        {
            Selected = updated;
        }

        Refresh();
        OnPropertyChanged(nameof(EmptyMessage));
        return true;
    }

    /// <summary>Creates an appointment from a filled-in form, then shows it selected in the list.</summary>
    /// <returns>True when it was created; false when the server refused and the form should reopen (#1135).</returns>
    public async Task<bool> CreateAppointmentAsync(CreateTarget target, AppointmentEditViewModel form)
    {
        if (_api is null)
        {
            return false;
        }

        try
        {
            var created = await _api.StructuredEditors.CreateWithRowAsync(target.CreateHref, form.ToPayload());
            var collection = Collections.FirstOrDefault(c => c.IsChecked && c.Collection.Id == target.CollectionId);
            if (created is not null && collection is not null && FitsLoadedWindow(created))
            {
                // The create response IS the listing row (ADR 1280): place it in the loaded month's order
                // instead of re-reading every checked calendar.
                var row = RowOf(created, collection);
                var index = 0;
                while (index < Appointments.Count && CompareAppointment(Appointments[index], row) <= 0)
                {
                    index++;
                }

                Appointments.Insert(index, row);
                Selected = row;
                Refresh();
                OnPropertyChanged(nameof(EmptyMessage));
            }
            else
            {
                await ReloadAppointmentsAsync();

                // By the id the server returned, not by the summary the form holds — the server decides the filed
                // name, and a second "Quarterly review" would otherwise select the first one or nothing at all.
                Selected = Appointments.FirstOrDefault(a => a.Id == created?.Id) ?? Selected;
            }

            Report(string.Format(Strings.Get("StApptCreated"), form.Summary, target.DisplayName));
            return true;
        }
        catch (Exception e)
        {
            // The message already carries the server's own sentence, including the values it computed.
            Report(string.Format(Strings.Get("StErrCreateAppt"), e.Message));
            return false;
        }
    }

}

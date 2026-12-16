using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Alcifra.DesktopClient.Services;

namespace Alcifra.DesktopClient.ViewModels;

// Backs the Ctrl/Cmd+P profile manager (owner interview 2026-12-14/15; the only profile surface since the
// simplified logon window, owner interview 2026-12-15). It lists the Profiles with New / Edit / Copy / Delete
// and the shared profile dialog, and a Servers… button opens the Servers dialog (the Server records' own
// list). Selecting a profile shows which server it signs in to and under which username.
public sealed partial class ProfileManagerViewModel : ObservableObject
{
    private ServerConfig _config = new();

    public ObservableCollection<ProfileRecord> Profiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(SelectedServerName))]
    [NotifyPropertyChangedFor(nameof(SelectedServerUrl))]
    [NotifyPropertyChangedFor(nameof(SelectedUsername))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private ProfileRecord? _selected;

    public bool HasSelection => Selected is not null;

    public string SelectedServerName => ServerProfileStore.ServerOf(_config, Selected)?.Name ?? string.Empty;

    public string SelectedServerUrl => ServerProfileStore.ServerOf(_config, Selected)?.ApiRootUrl ?? string.Empty;

    public string SelectedUsername => Selected?.Username ?? string.Empty;

    public bool CanDelete => Profiles.Count > 1 && Selected is not null;

    public ProfileManagerViewModel()
    {
        Refresh(preferProfileId: null);
    }

    /// <summary>Re-reads the store (after a profile dialog, a delete, or the Servers dialog) and keeps the
    /// selection by its stable id where it still exists.</summary>
    public void Refresh(Guid? preferProfileId = null)
    {
        var keepId = preferProfileId ?? Selected?.Id;
        _config = ServerProfileStore.Load();
        Profiles.Clear();
        foreach (var profile in _config.Profiles)
        {
            Profiles.Add(profile);
        }

        Selected = (keepId is { } id ? Profiles.FirstOrDefault(p => p.Id == id) : null)
            ?? ServerProfileStore.LastSelectedProfile(_config);
        OnPropertyChanged(nameof(CanDelete));
    }

    /// <summary>Deletes the selected profile unless it is the last one; returns whether it was removed.</summary>
    public bool DeleteSelected()
    {
        if (Selected is not { } profile || Profiles.Count <= 1 || !ServerProfileStore.TryDeleteProfile(profile.Id))
        {
            return false;
        }

        Refresh();
        return true;
    }
}

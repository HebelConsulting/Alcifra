using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

/// <summary>The three ways the shared profile dialog opens: a fresh profile, an existing one, or a copy of one.</summary>
public enum ProfileDialogMode
{
    New,
    Edit,
    Copy,
}

/// <summary>
/// Backs the shared New / Edit / Copy profile dialog (owner interview 2026-12-14/15) — the same dialog the
/// logon window and the in-app profile manager open. A profile is a name, the username it signs in as (the
/// login_hint binding stays, ADR 0930/#1774) and a Server record chosen from the picker; a server may back
/// several profiles. The server picker's siblings (New server… / Servers…) are handled by the dialog view, which
/// calls <see cref="RefreshServers"/> when the Servers dialog closed.
/// </summary>
public sealed partial class ProfileEditViewModel : ObservableObject
{
    private readonly Guid? _editingId;

    public ProfileDialogMode Mode { get; }

    public ObservableCollection<ServerRecord> Servers { get; } = [];

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _username = string.Empty;
    [ObservableProperty] private ServerRecord? _selectedServer;
    [ObservableProperty] private string _error = string.Empty;

    public string Title => Mode switch
    {
        ProfileDialogMode.New => Strings.Get("PfTitleNew"),
        ProfileDialogMode.Edit => Strings.Get("PfTitleEdit"),
        ProfileDialogMode.Copy => Strings.Get("PfTitleCopy"),
        _ => Strings.Get("PfTitleNew"),
    };

    private ProfileEditViewModel(ProfileDialogMode mode, Guid? editingId)
    {
        Mode = mode;
        _editingId = editingId;
    }

    /// <summary>Builds the dialog's state from the store. <paramref name="profileId"/> is required for Edit and
    /// Copy; New opens empty with the first server preselected.</summary>
    public static ProfileEditViewModel Create(ProfileDialogMode mode, Guid? profileId = null)
    {
        var vm = new ProfileEditViewModel(mode, mode == ProfileDialogMode.Edit ? profileId : null);
        var config = ServerProfileStore.Load();
        foreach (var server in config.Servers)
        {
            vm.Servers.Add(ServerProfileStore.CopyOf(server));
        }

        var source = profileId is { } id ? config.Profiles.FirstOrDefault(p => p.Id == id) : null;
        if (mode is ProfileDialogMode.Edit or ProfileDialogMode.Copy && source is null)
        {
            throw new ArgumentException($"No profile '{profileId}' exists.", nameof(profileId));
        }

        if (source is not null)
        {
            vm.Name = mode == ProfileDialogMode.Copy
                ? CopyName(source.Name, config.Profiles.Select(p => p.Name))
                : source.Name;
            vm.Username = source.Username ?? string.Empty;
            vm.SelectedServer = vm.Servers.FirstOrDefault(s => s.Id == source.ServerId) ?? vm.Servers.FirstOrDefault();
        }
        else
        {
            vm.SelectedServer = vm.Servers.FirstOrDefault();
        }

        return vm;
    }

    /// <summary>Re-reads the Server records after the Servers dialog closed (one may have been created, edited
    /// or removed). The selection follows <paramref name="preferServerId"/> when it still exists, else the
    /// previously selected id, else the first server.</summary>
    public void RefreshServers(Guid? preferServerId = null)
    {
        var keepId = preferServerId ?? SelectedServer?.Id;
        Servers.Clear();
        foreach (var server in ServerProfileStore.Load().Servers)
        {
            Servers.Add(ServerProfileStore.CopyOf(server));
        }

        SelectedServer = Servers.FirstOrDefault(s => s.Id == keepId) ?? Servers.FirstOrDefault();
    }

    /// <summary>Validates and persists the profile. On a refusal the dialog stays open with the localized reason
    /// in <see cref="Error"/>; returns false.</summary>
    public bool TrySave()
    {
        var config = ServerProfileStore.Load();
        var others = config.Profiles
            .Where(p => Mode != ProfileDialogMode.Edit || p.Id != _editingId)
            .Select(p => p.Name);
        if (Alcifra.Presentation.ServerProfileRules.ProfileProblem(Name, others) is { } problem)
        {
            Error = Strings.Get(problem);
            return false;
        }

        if (SelectedServer is not { } server || config.Servers.All(s => s.Id != server.Id))
        {
            Error = Strings.Get("PfErrServerRequired");
            return false;
        }

        var name = Name.Trim();
        var username = Username.Trim() is { Length: > 0 } typed ? typed : null;
        if (Mode == ProfileDialogMode.Edit && config.Profiles.FirstOrDefault(p => p.Id == _editingId) is { } existing)
        {
            existing.Name = name;
            existing.Username = username;
            existing.ServerId = server.Id;
        }
        else
        {
            config.Profiles.Add(new ProfileRecord
            {
                Id = Guid.NewGuid(),
                Name = name,
                Username = username,
                ServerId = server.Id,
            });
        }

        ServerProfileStore.Save(config);
        return true;
    }

    // A copy opens with a free name derived from its source: "<name> (copy)", then a counter if that is taken.
    private static string CopyName(string sourceName, IEnumerable<string> takenNames)
    {
        var taken = takenNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = string.Format(Strings.Get("PfCopyName"), sourceName);
        for (var n = 2; taken.Contains(candidate); n++)
        {
            candidate = $"{string.Format(Strings.Get("PfCopyName"), sourceName)} ({n})";
        }

        return candidate;
    }
}

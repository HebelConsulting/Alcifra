using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.UiEndToEndTests;

// The profiles rework (owner interview 2026-12-14/15): Server records (id, name, address, theme, environment,
// cached archive signing keys) and Profiles (name, username, server) are separate first-class records; a server
// may back several profiles; the old servers.json migrates silently. Pure store/VM tests — no server, no display.
[Collection(UiCollection.Name)]
public class DesktopProfilesTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), $"profiles-{Guid.NewGuid():N}.json");

    public DesktopProfilesTests() => ServerProfileStore.PathOverride = _tmp;

    public void Dispose()
    {
        ServerProfileStore.PathOverride = null;
        if (File.Exists(_tmp))
        {
            File.Delete(_tmp);
        }
    }

    [Fact]
    public void Silent_migration_turns_each_old_row_into_a_server_and_a_profile()
    {
        File.WriteAllText(_tmp, """
            {
              "Servers": [
                { "Name": "Anna", "Username": "anna@example.com", "ApiRootUrl": "https://anna.example", "Theme": "production", "Environment": "production", "ArchiveSigningKeysPem": ["PEM-A"] },
                { "Name": "Tom", "Username": null, "ApiRootUrl": "https://tom.example", "Theme": null, "Environment": "", "ArchiveSigningKeysPem": [] }
              ],
              "LastServer": "Tom",
              "LastUsername": "legacy@example.com",
              "LastLanguage": "it"
            }
            """);

        var config = ServerProfileStore.Load();

        Assert.Equal(2, config.Servers.Count);
        Assert.Equal(2, config.Profiles.Count);
        var annaServer = config.Servers.Single(s => s.Name == "Anna");
        Assert.Equal("production", annaServer.Theme);
        Assert.Equal("production", annaServer.Environment);
        Assert.Equal(["PEM-A"], annaServer.ArchiveSigningKeysPem);
        var annaProfile = config.Profiles.Single(p => p.Name == "Anna");
        Assert.Equal("anna@example.com", annaProfile.Username);
        Assert.Equal(annaServer.Id, annaProfile.ServerId);
        var tomProfile = config.Profiles.Single(p => p.Name == "Tom");
        Assert.Equal(config.Servers.Single(s => s.Name == "Tom").Id, tomProfile.ServerId);
        Assert.Equal("legacy@example.com", tomProfile.Username); // legacy seed on the last-selected profile
        Assert.Equal(tomProfile.Id, config.LastProfile);
        Assert.Equal("it", config.LastLanguage);

        // Persisted once in the new shape; ids stay stable on the next load.
        var again = ServerProfileStore.Load();
        Assert.Equal(config.Profiles.Select(p => p.Id), again.Profiles.Select(p => p.Id));
        Assert.Contains("\"Profiles\"", File.ReadAllText(_tmp));
    }

    [Fact]
    public void One_server_may_back_several_profiles_and_copy_edit_new_round_trip()
    {
        var server = new ServerRecord
        {
            Name = "Office",
            ApiRootUrl = "https://office.example",
            Theme = "production",
            Environment = "production",
            ArchiveSigningKeysPem = ["PEM"],
        };
        var first = new ProfileRecord { Name = "Anna", Username = "anna@example.com", ServerId = server.Id };
        ServerProfileStore.Save(new ServerConfig { Servers = [server], Profiles = [first], LastProfile = first.Id });

        // Copy: prefilled unique name, same username + server; saving adds a second profile on the SAME server.
        var copy = ProfileEditViewModel.Create(ProfileDialogMode.Copy, first.Id);
        Assert.Equal("Anna (copy)", copy.Name);
        Assert.Equal("anna@example.com", copy.Username);
        Assert.Equal(server.Id, copy.SelectedServer!.Id);
        Assert.True(copy.TrySave());

        var stored = ServerProfileStore.Load();
        Assert.Equal(2, stored.Profiles.Count);
        Assert.Single(stored.Servers);
        var copyRecord = stored.Profiles.Single(p => p.Name == "Anna (copy)");
        Assert.Equal(first.ServerId, copyRecord.ServerId);
        Assert.NotEqual(first.Id, copyRecord.Id);
        // A second copy of the same source picks the next free name while "Anna (copy)" exists.
        Assert.Equal("Anna (copy) (2)", ProfileEditViewModel.Create(ProfileDialogMode.Copy, first.Id).Name);

        // Edit the copy: rename, change account, keep the server; the source profile and the server stay untouched.
        var edit = ProfileEditViewModel.Create(ProfileDialogMode.Edit, copyRecord.Id);
        edit.Name = "Anna (work)";
        edit.Username = "anna@work.example";
        Assert.True(edit.TrySave());

        stored = ServerProfileStore.Load();
        var edited = stored.Profiles.Single(p => p.Name == "Anna (work)");
        Assert.Equal(copyRecord.Id, edited.Id);
        Assert.Equal("anna@work.example", edited.Username);
        Assert.Equal(server.Id, edited.ServerId);
        Assert.Equal("anna@example.com", stored.Profiles.Single(p => p.Name == "Anna").Username);
        var serverAfter = stored.Servers.Single();
        Assert.Equal("production", serverAfter.Theme);
        Assert.Equal("production", serverAfter.Environment);
        Assert.Equal(["PEM"], serverAfter.ArchiveSigningKeysPem);
        Assert.Contains("\"Profiles\"", File.ReadAllText(_tmp));
    }

    [Fact]
    public void A_profile_needs_a_unique_name_and_a_server()
    {
        var server = new ServerRecord { Name = "Office", ApiRootUrl = "https://office.example" };
        var existing = new ProfileRecord { Name = "Office", ServerId = server.Id };
        ServerProfileStore.Save(new ServerConfig { Servers = [server], Profiles = [existing], LastProfile = existing.Id });

        var vm = ProfileEditViewModel.Create(ProfileDialogMode.New);
        Assert.Equal(ProfileDialogMode.New, vm.Mode);
        Assert.Equal(server.Id, vm.SelectedServer!.Id); // the first server is preselected

        vm.Name = "  ";
        Assert.False(vm.TrySave());
        Assert.Equal(Strings.Get("PfErrNameRequired"), vm.Error);

        vm.Name = "office"; // names compare ignoring case
        Assert.False(vm.TrySave());
        Assert.Equal(Strings.Get("PfErrDuplicateName"), vm.Error);

        vm.Name = "Work";
        vm.SelectedServer = null;
        Assert.False(vm.TrySave());
        Assert.Equal(Strings.Get("PfErrServerRequired"), vm.Error);

        vm.SelectedServer = vm.Servers.Single();
        Assert.True(vm.TrySave());
        var stored = ServerProfileStore.Load();
        Assert.Equal("Work", stored.Profiles.Single(p => p.Name == "Work").Name);
        Assert.Null(stored.Profiles.Single(p => p.Name == "Work").Username); // blank username is stored as none
    }

    [Fact]
    public void The_last_profile_cannot_be_deleted_and_removing_the_last_selected_picks_another()
    {
        var server = new ServerRecord { Name = "Office", ApiRootUrl = "https://office.example" };
        var first = new ProfileRecord { Name = "First", ServerId = server.Id };
        var second = new ProfileRecord { Name = "Second", ServerId = server.Id };
        ServerProfileStore.Save(new ServerConfig { Servers = [server], Profiles = [first, second], LastProfile = second.Id });

        var manager = new ProfileManagerViewModel();
        Assert.Equal(2, manager.Profiles.Count);
        Assert.True(manager.CanDelete);
        Assert.Equal("Second", manager.Selected!.Name); // the remembered profile

        // Delete the remembered last-selected profile → the first remaining becomes the remembered one.
        Assert.True(manager.DeleteSelected());
        Assert.Single(manager.Profiles);
        Assert.Equal("First", manager.Selected!.Name);
        Assert.False(manager.CanDelete);
        Assert.Equal(manager.Profiles[0].Id, ServerProfileStore.Load().LastProfile);

        // The last one is kept.
        Assert.False(manager.DeleteSelected());
        Assert.Single(ServerProfileStore.Load().Profiles);
        Assert.False(ServerProfileStore.TryDeleteProfile(first.Id));
    }

    [Fact]
    public void A_server_a_profile_uses_cannot_be_removed_and_saving_another_keeps_its_fields()
    {
        var prod = new ServerRecord
        {
            Name = "Prod",
            ApiRootUrl = "https://prod.example",
            Theme = "production",
            Environment = "production",
            ArchiveSigningKeysPem = ["PEM-PROD"],
        };
        var dev = new ServerRecord { Name = "Dev", ApiRootUrl = "https://dev.example", Theme = "development", Environment = "development" };
        var unused = new ServerRecord { Name = "Unused", ApiRootUrl = "https://unused.example" };
        ServerProfileStore.Save(new ServerConfig
        {
            Servers = [prod, dev, unused],
            Profiles =
            [
                new ProfileRecord { Name = "P", ServerId = prod.Id },
                new ProfileRecord { Name = "D", ServerId = dev.Id },
            ],
        });

        var vm = new ServerManagerViewModel();
        vm.Selected = vm.Servers.Single(s => s.Name == "Prod");
        Assert.True(vm.RemoveCommand.CanExecute(null));
        vm.RemoveCommand.Execute(null);
        Assert.Equal(Strings.Get("SmErrInUse"), vm.Error);
        Assert.Equal(3, vm.Servers.Count);

        // An unused server can be removed.
        vm.Selected = vm.Servers.Single(s => s.Name == "Unused");
        vm.RemoveCommand.Execute(null);
        Assert.Equal(2, ServerProfileStore.Load().Servers.Count);

        // Editing Dev and saving preserves Prod's theme, environment and cached archive signing keys.
        vm.Selected = vm.Servers.Single(s => s.Name == "Dev");
        vm.EditCommand.Execute(null);
        vm.EditName = "Dev renamed";
        vm.SaveCommand.Execute(null);

        var stored = ServerProfileStore.Load();
        var prodAfter = stored.Servers.Single(s => s.Name == "Prod");
        Assert.Equal("production", prodAfter.Theme);
        Assert.Equal("production", prodAfter.Environment);
        Assert.Equal(["PEM-PROD"], prodAfter.ArchiveSigningKeysPem);
        Assert.Contains(stored.Servers, s => s.Name == "Dev renamed");
    }

    [Fact]
    public void Refreshing_the_logon_picker_picks_up_a_profile_saved_by_the_shared_dialog()
    {
        var server = new ServerRecord { Name = "Office", ApiRootUrl = "https://office.example" };
        var first = new ProfileRecord { Name = "First", Username = "first@example.com", ServerId = server.Id };
        ServerProfileStore.Save(new ServerConfig { Servers = [server], Profiles = [first], LastProfile = first.Id });

        var vm = new LogonViewModel();
        Assert.Single(vm.Profiles);
        Assert.False(vm.CanDeleteProfile);

        var dialog = ProfileEditViewModel.Create(ProfileDialogMode.New);
        dialog.Name = "Second";
        dialog.Username = "second@example.com";
        Assert.True(dialog.TrySave());

        vm.RefreshProfiles();
        Assert.Equal(2, vm.Profiles.Count);
        Assert.Equal("First", vm.SelectedProfile!.Name); // the selection stays on the profile the user had
        Assert.True(vm.CanDeleteProfile);

        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "Second");
        Assert.Equal("second@example.com", vm.SelectedProfileUsernameText);
        Assert.Equal("Office", vm.SelectedProfileServerText);
    }
}

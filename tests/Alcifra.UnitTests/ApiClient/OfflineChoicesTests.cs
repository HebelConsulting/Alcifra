using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// The shared offline-copy choices model (ADR 0923, ADR 1254): the same policy clamping and PIN-in-effect rules the
// phone and the desktop both apply, extracted so the two cannot drift.
public sealed class OfflineChoicesTests
{
    private static ProfileClient.OfflineCachePolicy Policy(
        bool allowed = true, bool notifications = true, bool openedDocuments = true, bool chosenFolders = true,
        string unlock = "UserChooses", string refresh = "UserChooses", int max = 15, bool pinOncePerSession = false) =>
        new(allowed, notifications, openedDocuments, chosenFolders, unlock, refresh, max, CanEdit: false, Href: "x", ETag: null)
        {
            PinOncePerSession = pinOncePerSession,
        };

    [Fact]
    public void The_tenant_narrows_what_the_user_chose()
    {
        var chosen = new OfflineChoices(Enabled: true, Notifications: true, OpenedDocuments: true, ChosenFolders: true,
            Unlock: CacheUnlock.Session, KeepUpdated: true, UnlockedMinutes: 60);

        Assert.False(chosen.Within(Policy(allowed: false)).Enabled);
        Assert.False(chosen.Within(Policy(notifications: false)).Notifications);
        Assert.False(chosen.Within(Policy(openedDocuments: false)).OpenedDocuments);
        Assert.False(chosen.Within(Policy(chosenFolders: false)).ChosenFolders);
        Assert.Equal(CacheUnlock.Document, chosen.Within(Policy(unlock: "Document")).Unlock);
        Assert.False(chosen.Within(Policy(refresh: "RemoveWhenNewer")).KeepUpdated);
        Assert.Equal(15, chosen.Within(Policy(max: 15)).UnlockedMinutes);
        Assert.Equal(chosen, chosen.Within(null));
    }

    [Fact]
    public void Where_the_user_chooses_their_choice_stands() =>
        Assert.Equal(CacheUnlock.Session, new OfflineChoices(Enabled: true, Unlock: CacheUnlock.Session).Within(Policy()).Unlock);

    [Fact]
    public void The_size_limit_choices_are_the_shared_ones() =>
        Assert.Equal([100, 250, 500, 1000, 2000, 0], OfflineChoices.SizeLimitChoices);

    [Fact]
    public void A_profile_that_never_opened_settings_keeps_the_PIN_where_the_tenant_allows_it() =>
        Assert.True(OfflineChoices.PinKept(new OfflineChoices(), Policy(pinOncePerSession: true), managedEveryDocument: false));

    [Fact]
    public void Before_the_policy_is_read_the_remembered_answer_applies()
    {
        Assert.True(OfflineChoices.PinKept(new OfflineChoices(ServerAllowsSessionPin: true), policy: null, managedEveryDocument: false));
        Assert.False(OfflineChoices.PinKept(new OfflineChoices(), policy: null, managedEveryDocument: false));
    }

    [Fact]
    public void The_device_management_cap_can_only_tighten_the_PIN()
    {
        Assert.False(OfflineChoices.PinKept(new OfflineChoices(Unlock: CacheUnlock.Session), Policy(pinOncePerSession: true), managedEveryDocument: true));
        Assert.Equal(PinReason.SetByDeviceManagement,
            OfflineChoices.InEffect(new OfflineChoices(Unlock: CacheUnlock.Session), Policy(pinOncePerSession: true), managedEveryDocument: true).Reason);
    }

    [Theory]
    [InlineData("UserChooses", CacheUnlock.Session, true, PinReason.YourChoice)]
    [InlineData("UserChooses", CacheUnlock.Document, false, PinReason.YourChoice)]
    [InlineData("Document", CacheUnlock.Session, false, PinReason.SetPerDocument)]
    [InlineData("Session", CacheUnlock.Document, true, PinReason.SetPerSession)]
    public void The_effective_line_reports_the_decision_and_why(string tenantUnlock, CacheUnlock userUnlock, bool kept, PinReason reason)
    {
        var shown = OfflineChoices.InEffect(new OfflineChoices(Unlock: userUnlock), Policy(unlock: tenantUnlock, pinOncePerSession: true), managedEveryDocument: false);
        Assert.Equal(new PinInEffect(kept, reason), shown);
        Assert.Equal(kept ? "TenantOcUnlockSession" : "TenantOcUnlockDocument", shown.ValueKey);
    }
}

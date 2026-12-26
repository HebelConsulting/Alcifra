using System.Globalization;
using Alcifra.Api.Documents;
using Alcifra.ApiClient;
using Alcifra.ApiClient.PasswordStore;
using Alcifra.Domain.Masks;
using Alcifra.Localization;

namespace Alcifra.UnitTests;

// The shared display rule for the server-created personal names (ADR 1266, #2012): the server publishes a stable
// personalKind from server-owned facts; every client renders a known kind through PersonalKinds.Label, never by
// matching the stored name. These pin the rule, the classifier, and the client models that carry it.
public class PersonalKindsTests
{
    public static TheoryData<string, string> StoredNamesAndEnglishLabels => new()
    {
        { PersonalKinds.MyDocuments, "My Documents" },
        { PersonalKinds.MyCalendar, "My Calendar" },
        { PersonalKinds.MyAddressbook, "My Addressbook" },
        { PersonalKinds.MyMailbox, "My Mailbox" },
        { PersonalKinds.Notebook, "Notebook" },
        { PersonalKinds.MyPasswords, "My Passwords" },
    };

    [Theory]
    [MemberData(nameof(StoredNamesAndEnglishLabels))]
    public void Every_known_personal_kind_has_a_label_in_each_language(string kind, string english)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            Assert.Equal(english, PersonalKinds.Label(kind, $"stored {kind}"));

            foreach (var language in new[] { "de", "it", "es" })
            {
                CultureInfo.CurrentUICulture = new CultureInfo(language);
                var label = PersonalKinds.Label(kind, english);
                Assert.NotEqual(english, label);
                Assert.False(string.IsNullOrWhiteSpace(label));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData(PersonalKinds.Intray, "Intray", "Eingangskorb")]
    [InlineData(PersonalKinds.Checkout, "Check-out", "Ausgecheckt")]
    public void The_virtual_launchers_use_the_tabs_own_words(string kind, string english, string german)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            Assert.Equal(english, PersonalKinds.Label(kind, english));

            CultureInfo.CurrentUICulture = new CultureInfo("de");
            Assert.Equal(german, PersonalKinds.Label(kind, english));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-kind")]
    [InlineData(PersonalKinds.PersonalRoot)]
    public void An_unknown_kind_and_the_personal_root_keep_the_stored_name(string? kind) =>
        Assert.Equal("Team Calendar", PersonalKinds.Label(kind, "Team Calendar"));

    [Fact]
    public void A_qualified_label_localizes_only_the_leaf_and_a_path_label_joins_its_parts()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de");
            Assert.Equal("Anna Berger / Mein Kalender",
                PersonalKinds.QualifiedLabel("Anna Berger", PersonalKinds.MyCalendar, "My Calendar"));
            Assert.Equal("Mein Kalender",
                PersonalKinds.QualifiedLabel(null, PersonalKinds.MyCalendar, "My Calendar"));

            var path = PersonalKinds.PathLabel(
                "Repositories",
                [("Anna Berger", null), ("My Documents", PersonalKinds.MyDocuments), ("Tax 2026", null)],
                "Repositories / Anna Berger / My Documents / Tax 2026");
            Assert.Equal("Repositories / Anna Berger / Meine Dokumente / Tax 2026", path);

            Assert.Equal("Repositories / Anna Berger",
                PersonalKinds.PathLabel("Repositories", [], "Repositories / Anna Berger"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    public static TheoryData<Guid, bool, Guid?, string> ProvisionedAtPersonalRoot => new()
    {
        { WellKnownMaskIds.MyDocuments, true, null, PersonalKinds.MyDocuments },
        { WellKnownMaskIds.Calendar, true, null, PersonalKinds.MyCalendar },
        { WellKnownMaskIds.Addressbook, true, null, PersonalKinds.MyAddressbook },
        { WellKnownMaskIds.Mailbox, true, null, PersonalKinds.MyMailbox },
        { WellKnownMaskIds.PasswordStore, true, null, PersonalKinds.MyPasswords },
    };

    [Theory]
    [MemberData(nameof(ProvisionedAtPersonalRoot))]
    public void The_provisioned_masks_at_a_personal_roots_first_level_carry_their_kind(
        Guid mask, bool parentIsPersonalRoot, Guid? parentMask, string expected) =>
        Assert.Equal(expected, PersonalKindRule.For(mask, parentIsPersonalRoot, parentMask));

    [Fact]
    public void The_notebook_is_known_by_its_mailbox_and_never_by_a_name()
    {
        Assert.Equal(PersonalKinds.Notebook,
            PersonalKindRule.For(WellKnownMaskIds.Notebook, parentIsPersonalRoot: false, parentMaskId: WellKnownMaskIds.Mailbox));

        Assert.Null(PersonalKindRule.For(WellKnownMaskIds.Notebook, parentIsPersonalRoot: false, parentMaskId: WellKnownMaskIds.Folder));
        Assert.Null(PersonalKindRule.For(WellKnownMaskIds.Notebook, parentIsPersonalRoot: true, parentMaskId: null));
    }

    [Fact]
    public void A_mask_outside_the_personal_first_level_is_not_a_personal_kind()
    {
        Assert.Null(PersonalKindRule.For(WellKnownMaskIds.Calendar, parentIsPersonalRoot: false, parentMaskId: null));
        Assert.Null(PersonalKindRule.For(WellKnownMaskIds.MyDocuments, parentIsPersonalRoot: false, parentMaskId: WellKnownMaskIds.Folder));
        Assert.Null(PersonalKindRule.For(WellKnownMaskIds.Addressbook, parentIsPersonalRoot: false, parentMaskId: WellKnownMaskIds.Calendar));
        Assert.Null(PersonalKindRule.For(WellKnownMaskIds.PasswordStore, parentIsPersonalRoot: false, parentMaskId: null));
        Assert.Null(PersonalKindRule.For(WellKnownMaskIds.Folder, parentIsPersonalRoot: true, parentMaskId: null));
        Assert.Null(PersonalKindRule.For(null, parentIsPersonalRoot: true, parentMaskId: null));
    }

    [Fact]
    public void The_shared_client_models_display_the_localized_label()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de");

            var node = new Node(Guid.NewGuid(), "My Calendar", HasChildren: false, HasVersions: false, HasSubfolders: false,
                HasReferences: false, PersonalKind: PersonalKinds.MyCalendar);
            Assert.Equal("Mein Kalender", node.DisplayName);

            var folder = new PasswordFolderInfo(Guid.NewGuid(), "My Passwords", IsStore: true, Guid.NewGuid(), IsPersonal: true,
                NeedsReseal: false, UrgentReseal: false, ReaderCertificateCount: 1, "\"1\"", [], LinkMap.Empty,
                ParentName: "Anna Berger", PersonalKind: PersonalKinds.MyPasswords);
            Assert.Equal("Anna Berger / Meine Passwörter", folder.Label);

            var collection = new DavCollection(Guid.NewGuid(), "Anna Berger / My Calendar", "My Calendar", "calendar", null,
                Writable: true, IsPersonalDefault: true, CanCreateEntries: true, LinkMap.Empty, "calendar",
                ParentName: "Anna Berger", PersonalKind: PersonalKinds.MyCalendar);
            Assert.Equal("Anna Berger / Mein Kalender", collection.Label);

            var hit = new SearchClient.SearchResult(Guid.NewGuid(), "My Documents", true, Guid.NewGuid(),
                "Repositories / Anna Berger / My Documents", "", PersonalKind: PersonalKinds.MyDocuments,
                PathParts: [new SearchClient.SearchPathPart("Anna Berger", null), new SearchClient.SearchPathPart("My Documents", PersonalKinds.MyDocuments)]);
            Assert.Equal("Meine Dokumente", hit.DisplayName);
            Assert.Equal("Archive / Anna Berger / Meine Dokumente", hit.DisplayPath); // TabRepositories in German

            var webNode = new Alcifra.Client.Models.BrowseNode(Guid.NewGuid(), "My Documents", false, false, false,
                PersonalKind: PersonalKinds.MyDocuments);
            Assert.Equal("Meine Dokumente", webNode.DisplayName);
            Assert.Equal("Meine Dokumente", webNode.Label);
            Assert.Equal("My Documents", webNode.Name);   // the stored name stays canonical
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}

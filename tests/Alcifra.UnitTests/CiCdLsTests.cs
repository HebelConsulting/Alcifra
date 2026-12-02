using Alcifra.ApiClient.PasswordStore;
using Alcifra.Pass.Commands;

namespace Alcifra.UnitTests;

// `apass cicd ls` (ADR 1084): discovery used to mean guessing wrong at `apply` and reading its error. The line shows
// plain index data only — a file key is marked, a variable shows its NAME, a target is named as apply prints it.
public sealed class CiCdLsTests
{
    [Fact]
    public void An_entry_shows_its_keys_marks_files_and_shows_variable_names_never_values()
    {
        var index = new CiCdIndexInfo(
            Targets: ["github:HebelConsulting/AlcifraPrivate", "github:HebelConsulting/AlcifraMobile"],
            SecretKeys: ["MACOS_CERT_P12_BASE64", "APPLE_TEAM_ID"],
            FileKeys: ["MACOS_CERT_P12_BASE64"],
            Variables: ["POSTPONED=false", "FLAVOUR=chocolate"]);

        var line = CiCdLsCommand.DescribeEntry("AppleNotarisationSettings", index);

        Assert.Equal(
            "AppleNotarisationSettings: keys MACOS_CERT_P12_BASE64 [file], APPLE_TEAM_ID; "
            + "variables POSTPONED, FLAVOUR; targets github:HebelConsulting/AlcifraPrivate, github:HebelConsulting/AlcifraMobile",
            line);
        Assert.DoesNotContain("chocolate", line);
        Assert.DoesNotContain("false", line);
    }

    [Fact]
    public void An_entry_with_nothing_but_a_value_says_none_rather_than_leaving_a_gap()
    {
        var line = CiCdLsCommand.DescribeEntry("Plain", new CiCdIndexInfo([], [], [], []));

        Assert.Equal("Plain: keys none; variables none; targets none", line);
    }
}

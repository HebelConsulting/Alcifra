using System.Text.Json;
using Alcifra.Cli.Commands;

namespace Alcifra.UnitTests;

// `alcifra certificates list` reads what the server answers. The core answers a bare array (ADR 0936); found live
// (Messenger demo, 2026-10-16) the command still expected the Encryption Module's wrapped shape and failed with
// "requires an element of type 'Object'". Either shape is read, so an older installation still lists.
public class CertificateListRowsTests
{
    private const string Row = """{"label":"Card","thumbprint":"AB","serial":"01","usable":true}""";

    [Theory]
    [InlineData("[" + Row + "]")]
    [InlineData("""{"certificates":[""" + Row + "]}")]
    [InlineData("""{"enrolled":[""" + Row + "]}")]
    public void The_core_array_and_the_modules_wrapped_answers_both_list(string json)
    {
        using var document = JsonDocument.Parse(json);
        var row = Assert.Single(CertificateListCommand.Rows(document.RootElement).ToList());
        Assert.Equal("Card", row.Label);
    }

    [Fact]
    public void The_android_presence_facts_are_read_and_shown_in_the_attestation_column()
    {
        const string json = """[{"label":"Phone","thumbprint":"AB","serial":"01","usable":true,"attestation":"attested","attestationRoot":"Android","userAuthType":1,"authTimeoutSeconds":60}]""";
        using var document = JsonDocument.Parse(json);

        var row = Assert.Single(CertificateListCommand.Rows(document.RootElement).ToList());

        Assert.Equal(1, row.UserAuthType);
        Assert.Equal(60, row.AuthTimeoutSeconds);
        Assert.Contains("user presence required, valid for 60 s", CertificateListCommand.Attestation(row), StringComparison.Ordinal);
    }

    [Fact]
    public void An_offline_signing_row_carries_its_purpose_and_device()
    {
        var deviceId = Guid.NewGuid();
        var json = $$"""[{"label":"Laptop","serial":"02","usable":true,"purpose":"offlineSigning","deviceId":"{{deviceId}}","deviceName":"Work laptop"}]""";
        using var document = JsonDocument.Parse(json);

        var row = Assert.Single(CertificateListCommand.Rows(document.RootElement).ToList());

        Assert.Equal("offlineSigning", row.Purpose);
        Assert.Equal(deviceId, row.DeviceId);
        Assert.Equal("Work laptop", row.DeviceName);
    }

    [Fact]
    public void A_row_without_a_purpose_is_a_reader()
    {
        using var document = JsonDocument.Parse("[" + Row + "]");

        var row = Assert.Single(CertificateListCommand.Rows(document.RootElement).ToList());

        Assert.Equal("reader", row.Purpose);
        Assert.Null(row.DeviceId);
    }
}

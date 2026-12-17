using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.UnitTests;

// The desktop's inline token list matches a card's certificate against "your enrolled certificates" by thumbprint;
// the server's listing already carries it, and the shared parser must not drop it (#2843).
public class EnrolledCertificateParseTests
{
    [Fact]
    public void The_listing_thumbprint_is_parsed_for_token_matching()
    {
        using var document = JsonDocument.Parse(
            """{"label":"YubiKey","thumbprint":"AB12CD","serial":"01","usable":true,"attestation":"attested"}""");

        var row = EnrolledCertificatesClient.Parse(document.RootElement);

        Assert.Equal("AB12CD", row.Thumbprint);
        Assert.Equal("attested", row.Attestation);
    }

    [Fact]
    public void An_answer_without_a_thumbprint_leaves_it_empty()
    {
        using var document = JsonDocument.Parse("""{"label":"Old server","serial":"01","usable":true}""");

        Assert.Equal(string.Empty, EnrolledCertificatesClient.Parse(document.RootElement).Thumbprint);
    }

    [Fact]
    public void The_android_presence_facts_are_parsed()
    {
        using var document = JsonDocument.Parse(
            """{"label":"Phone","serial":"01","usable":true,"attestation":"attested","userAuthType":1,"authTimeoutSeconds":60}""");

        var row = EnrolledCertificatesClient.Parse(document.RootElement);

        Assert.Equal(1, row.UserAuthType);
        Assert.Equal(60, row.AuthTimeoutSeconds);
    }
}

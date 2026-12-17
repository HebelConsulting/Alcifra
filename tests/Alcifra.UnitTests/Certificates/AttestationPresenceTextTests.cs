using Alcifra.Presentation;

namespace Alcifra.UnitTests.Certificates;

// What an Android phone key's attestation says about user presence (#2575): the shared rule both clients apply to the
// raw userAuthType / authTimeout facts (ADR 1127).
public class AttestationPresenceTextTests
{
    [Fact]
    public void No_statement_is_null()
    {
        Assert.Null(CertificateAttestationText.PhoneKeyPresence(null, null));
        Assert.Null(CertificateAttestationText.PhoneKeyPresence(null, 60));
    }

    [Fact]
    public void Zero_user_auth_type_is_no_presence_required()
    {
        var presence = CertificateAttestationText.PhoneKeyPresence(0, null);
        Assert.NotNull(presence);
        Assert.Equal("EnrolPhoneKeyNoPresence", presence!.Value.Key);
        Assert.Null(presence.Value.WindowSeconds);
    }

    [Fact]
    public void A_positive_type_without_a_timeout_is_every_use()
    {
        var presence = CertificateAttestationText.PhoneKeyPresence(3, 0);
        Assert.NotNull(presence);
        Assert.Equal("EnrolPhoneKeyPresenceEveryUse", presence!.Value.Key);
        Assert.Null(presence.Value.WindowSeconds);

        Assert.Equal("EnrolPhoneKeyPresenceEveryUse", CertificateAttestationText.PhoneKeyPresence(3, null)!.Value.Key);
    }

    [Fact]
    public void A_positive_timeout_is_a_window()
    {
        var presence = CertificateAttestationText.PhoneKeyPresence(1, 90);
        Assert.NotNull(presence);
        Assert.Equal("EnrolPhoneKeyPresenceWindow", presence!.Value.Key);
        Assert.Equal(90, presence.Value.WindowSeconds);
    }
}

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Cli.Commands;
using Alcifra.Cli.Infrastructure;
using Alcifra.HardwareKeys;

namespace Alcifra.UnitTests;

/// <summary>
/// Token-aware enrolment (the CLI's <c>--from-card</c>): one hardware token's reader and offline-signing
/// certificates are discovered, paired and labelled in one plan, and tokens that cannot be paired unambiguously
/// are refused rather than guessed.
/// </summary>
public sealed class CertificateTokenEnrolmentTests
{
    [Fact]
    public void One_token_carrying_a_reader_and_a_signing_certificate_is_one_plan()
    {
        var reader = Found("40123757", "9d", ReaderCertificate("florian.hebel@hebel.dev"), "YubiKey PIV #40123757");
        var signing = Found("40123757", "9c", SigningCertificate("florian.hebel@hebel.dev"), "YubiKey PIV #40123757");

        var tokens = CertificateTokenEnrolment.Discover([reader, signing]);
        var token = CertificateTokenEnrolment.Select(tokens, null);
        var plan = CertificateTokenEnrolment.Plan(token);

        Assert.Equal("40123757", token.Serial);
        Assert.Equal(["reader", "offline-signing"], plan.Select(one => one.Use switch
        {
            CardCertificateUse.Reader => "reader",
            CardCertificateUse.OfflineSigning => "offline-signing",
            _ => "none",
        }));
        Assert.Equal("YubiKey PIV #40123757 (reader)", CertificateTokenEnrolment.LabelFor(token, plan[0], null));
        Assert.Equal("YubiKey PIV #40123757 (offline signing)", CertificateTokenEnrolment.LabelFor(token, plan[1], null));
        Assert.Equal("My key (reader)", CertificateTokenEnrolment.LabelFor(token, plan[0], "My key"));
    }

    [Fact]
    public void Other_hardware_tokens_are_paired_by_token_serial_and_label_not_by_piv_slot_names()
    {
        var reader = Found("OTHER-SERIAL", "Key Management", ReaderCertificate("anna@example.test"), "OpenSC card");
        var signing = Found("OTHER-SERIAL", "Digital Signature", SigningCertificate("anna@example.test"), "OpenSC card");

        var token = Assert.Single(CertificateTokenEnrolment.Discover([signing, reader]));

        Assert.Equal(["OpenSC card"], new[] { token.Label });
        Assert.Equal(2, CertificateTokenEnrolment.Plan(token).Count);
    }

    [Fact]
    public void A_token_carrying_only_one_usable_certificate_still_enrols_that_one()
    {
        var signing = Found("40123757", "9c", SigningCertificate("florian.hebel@hebel.dev"), "YubiKey PIV #40123757");

        var token = Assert.Single(CertificateTokenEnrolment.Discover([signing]));

        var only = Assert.Single(CertificateTokenEnrolment.Plan(token));
        Assert.True(only.IsOfflineSigning);
    }

    [Fact]
    public void Certificates_that_are_neither_reader_nor_signing_are_not_part_of_the_plan()
    {
        var auth = Found("40123757", "9a", AuthenticationCertificate(), "YubiKey PIV #40123757");

        Assert.Empty(CertificateTokenEnrolment.Discover([auth]));
    }

    [Fact]
    public void More_than_one_token_needs_to_be_named()
    {
        var first = Found("A", "9d", ReaderCertificate("a@example.test"), "Card A");
        var second = Found("B", "9d", ReaderCertificate("b@example.test"), "Card B");
        var tokens = CertificateTokenEnrolment.Discover([first, second]);

        var refusal = Assert.Throws<CliException>(() => CertificateTokenEnrolment.Select(tokens, null));
        Assert.Contains("--token", refusal.Message, StringComparison.Ordinal);

        Assert.Equal("B", CertificateTokenEnrolment.Select(tokens, "B").Serial);
        Assert.Equal("A", CertificateTokenEnrolment.Select(tokens, "Card A").Serial);
        Assert.Throws<CliException>(() => CertificateTokenEnrolment.Select(tokens, "missing"));
    }

    [Fact]
    public void Two_certificates_of_the_same_use_on_one_token_are_refused_rather_than_guessed()
    {
        var first = Found("40123757", "9d", ReaderCertificate("a@example.test"), "YubiKey PIV #40123757");
        var second = Found("40123757", "9a", ReaderCertificate("b@example.test"), "YubiKey PIV #40123757");
        var token = Assert.Single(CertificateTokenEnrolment.Discover([first, second]));

        var refusal = Assert.Throws<CliException>(() => CertificateTokenEnrolment.Plan(token));
        Assert.Contains("--file", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void No_usable_certificate_says_so()
    {
        var refusal = Assert.Throws<CliException>(() => CertificateTokenEnrolment.Select([], null));

        Assert.Contains("No configured card or token", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_accept_from_card_and_refuse_combining_it_with_a_file()
    {
        WithToken(() =>
        {
            Assert.True(FromCard().Validate().Successful);

            var refusal = FromCard(file: "/tmp/cert.pem").Validate();
            Assert.False(refusal.Successful);
            Assert.Contains("--from-card", refusal.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Settings_still_need_a_file_without_from_card()
    {
        WithToken(() =>
        {
            var refusal = Settings().Validate();

            Assert.False(refusal.Successful);
            Assert.Contains("--from-card", refusal.Message, StringComparison.Ordinal);
        });
    }

    private static void WithToken(Action action)
    {
        var previous = Environment.GetEnvironmentVariable(Alcifra.Presentation.WireNames.TokenVariable);
        Environment.SetEnvironmentVariable(Alcifra.Presentation.WireNames.TokenVariable, "test-token");
        try
        {
            action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(Alcifra.Presentation.WireNames.TokenVariable, previous);
        }
    }

    private static CertificateEnrolSettings FromCard(string? file = null) => new()
    {
        FromCard = true,
        Token = "40123757",
        File = file,
        DeviceName = "Florian's MacBook",
        Url = "https://archive.example.test",
    };

    private static CertificateEnrolSettings Settings() => new()
    {
        Url = "https://archive.example.test",
    };

    private static CardCertificates.Found Found(string serial, string objectLabel, X509Certificate2 certificate, string tokenLabel) =>
        new(tokenLabel, serial, objectLabel, certificate);

    private static X509Certificate2 ReaderCertificate(string email) =>
        NewCertificate("CN=Florian Hebel", email, X509KeyUsageFlags.KeyEncipherment);

    private static X509Certificate2 SigningCertificate(string email)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Florian Hebel", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        San(request, email);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static X509Certificate2 AuthenticationCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Florian Hebel", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.2") }, critical: false));   // clientAuth only
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static X509Certificate2 NewCertificate(string subject, string email, X509KeyUsageFlags usage)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        San(request, email);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static void San(CertificateRequest request, string email)
    {
        var san = new SubjectAlternativeNameBuilder();
        san.AddEmailAddress(email);
        request.CertificateExtensions.Add(san.Build());
    }
}

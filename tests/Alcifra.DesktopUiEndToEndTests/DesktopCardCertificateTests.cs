using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.Views;
using Alcifra.HardwareKeys;
using Microsoft.Extensions.Logging;

namespace Alcifra.UiEndToEndTests;

// Reading a certificate off a card or token, as the third way to register one (#1398, ADR 0831).
//
// WHAT CAN AND CANNOT BE TESTED HERE. No test has a card, so the PKCS#11 walk itself is verified by the
// `--card-test` hook against real hardware and by nothing else — pretending otherwise with a fake would prove
// the client agrees with the fake. What IS testable is everything around it: where the module is looked for,
// what the classifier says about a certificate, and that the seam is a seam.
//
// The classifier is the part worth pinning, because its most important behaviour is a NEGATIVE one: it must
// not refuse a certificate whose stated key usage omits key encipherment. The card this was built against
// carries exactly such a certificate and decrypts a real CMS envelope anyway, so a guard that "helpfully"
// filtered those out would reject hardware measured to work.
// IN NO COLLECTION, and that is checked rather than assumed — #1401 was filed the same day about exactly this
// hazard. These tests do mutate process-global statics, but they are the ONLY class that touches
// CardCertificates.Reader or ModulePathOverride, and xUnit runs a class's own methods sequentially. So there is
// nothing to race with. If another class ever starts setting either, this needs to join it in one collection.
[Collection(UiCollection.Name)]
public class DesktopCardCertificateTests : IDisposable
{
    private readonly Func<string, IReadOnlyList<CardCertificates.Found>> _originalReader = CardCertificates.Reader;
    private readonly string? _originalOverride = CardCertificates.ModulePathOverride;
    private readonly string? _originalModulesPath = Pkcs11ModuleStore.PathOverride;
    private readonly ILogger _originalLogger = ApiClientSettings.Logger;

    public void Dispose()
    {
        CardCertificates.Reader = _originalReader;
        CardCertificates.ModulePathOverride = _originalOverride;
        Pkcs11ModuleStore.PathOverride = _originalModulesPath;
        ApiClientSettings.Logger = _originalLogger;
    }

    [Fact]
    public void A_key_usage_that_omits_encipherment_is_a_NOTE_and_never_a_refusal()
    {
        // The measured case: a YubiKey PIV Key Management certificate issued by our own CA states
        // DigitalSignature only, and opens a real envelope regardless — neither EnvelopedCms nor the token
        // enforces keyUsage. So this reports a concern; it must never be turned into a filter.
        var certificate = NewCertificate(X509KeyUsageFlags.DigitalSignature);

        Assert.Equal(CardCertificates.Concerns.KeyUsage,
            CardCertificates.Concern(certificate, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_certificate_that_states_key_encipherment_raises_nothing()
    {
        var certificate = NewCertificate(X509KeyUsageFlags.KeyEncipherment);

        Assert.Equal(CardCertificates.Concerns.None,
            CardCertificates.Concern(certificate, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_certificate_with_no_stated_key_usage_raises_nothing()
    {
        // No extension means no claim, which is not the same as a claim that excludes us. Refusing here would
        // reject the plainest certificates there are.
        var certificate = NewCertificate(usage: null);

        Assert.Equal(CardCertificates.Concerns.None,
            CardCertificates.Concern(certificate, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(-400, CardCertificates.Concerns.Expired)]
    [InlineData(400, CardCertificates.Concerns.NotYetValid)]
    public void Validity_is_reported_before_key_usage(int daysFromNow, CardCertificates.Concerns expected)
    {
        // Order matters: an expired certificate that ALSO has an unhelpful key usage should say it is expired,
        // because that is the one the server will actually refuse.
        var now = DateTimeOffset.UtcNow;
        var certificate = NewCertificate(X509KeyUsageFlags.DigitalSignature,
            notBefore: now.AddDays(daysFromNow - 1), notAfter: now.AddDays(daysFromNow));

        Assert.Equal(expected, CardCertificates.Concern(certificate, now));
    }

    [Fact]
    public void The_module_is_looked_for_where_this_platform_puts_it()
    {
        // Not an assertion about THIS machine — a candidate list that quietly became empty on some platform
        // would make the feature silently unavailable there, which is exactly the failure the Browse fallback
        // exists to rescue and nobody would notice.
        var candidates = CardCertificates.ModuleCandidates();

        Assert.NotEmpty(candidates);
        Assert.All(candidates, path => Assert.True(Path.IsPathRooted(path), $"not an absolute path: {path}"));

        // macOS carries BOTH, which looks like sloppiness and is not: OpenSC ships `opensc-pkcs11.so` even
        // there, while Yubico's own module is a proper `libykcs11.dylib`. Pinning one extension per platform
        // was right while OpenSC was the only candidate and became wrong the moment libykcs11 joined.
        string[] expected = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? [".dll"]
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? [".so", ".dylib"]
            : [".so"];

        Assert.All(candidates, path => Assert.Contains(Path.GetExtension(path), expected));

        // Yubico's module comes FIRST, and this is the assertion that matters rather than a tidiness check:
        // it is the ONLY one that can derive an X25519 shared secret (opensc-pkcs11 refuses the identical
        // call with CKR_KEY_TYPE_INCONSISTENT), so an OpenSC-first order makes a modern card's certificate
        // visible, registrable and unusable.
        Assert.Contains("ykcs11", candidates[0]);
    }

    [Fact]
    public void A_chosen_module_path_wins_over_the_probe_but_only_if_it_exists()
    {
        // The Browse fallback's contract. A remembered path whose file has gone — an uninstall, an external
        // drive — must fall back to probing rather than making the feature permanently broken.
        var real = Path.Combine(Path.GetTempPath(), $"sa-module-{Guid.NewGuid():N}.so");
        File.WriteAllText(real, "not really a module");
        try
        {
            CardCertificates.ModulePathOverride = real;
            Assert.Equal(real, CardCertificates.FindModule());

            CardCertificates.ModulePathOverride = Path.Combine(Path.GetTempPath(), $"gone-{Guid.NewGuid():N}.so");
            Assert.NotEqual(CardCertificates.ModulePathOverride, CardCertificates.FindModule());
        }
        finally
        {
            File.Delete(real);
        }
    }

    [Fact]
    public void The_reader_is_a_seam_so_the_dialog_can_be_exercised_without_hardware()
    {
        // Anti-vacuous for the tests above: they replace nothing, so this is what proves the walk is reachable
        // through a seam at all rather than hard-wired into the dialog.
        var certificate = NewCertificate(X509KeyUsageFlags.KeyEncipherment);
        CardCertificates.Reader = _ =>
            [new CardCertificates.Found("Test token", "0001", "Certificate for Key Management", certificate)];

        var found = Assert.Single(CardCertificates.Read("/nowhere/opensc-pkcs11.so"));

        Assert.Equal("Test token", found.TokenLabel);
        Assert.Contains("-----BEGIN CERTIFICATE-----", found.Pem, StringComparison.Ordinal);

        // The PEM is what gets registered, so it has to round-trip back to the same certificate — a wrong
        // encoding here would register something the server parses into a different key.
        Assert.Equal(certificate.RawData, X509Certificate2.CreateFromPem(found.Pem).RawData);
    }

    [Fact]
    public void A_KEY_AGREEMENT_certificate_raises_no_concern()
    {
        // The certificate an EC card issues, and it used to be flagged as unsuitable. The predicate knew
        // keyEncipherment and dataEncipherment only — both RSA notions — so a card whose key AGREES rather
        // than receives a wrapped key was reported to its holder as unusable. Proven against real hardware
        // since: a P-256 key in PIV slot 9D derives correctly.
        var certificate = NewCertificate(X509KeyUsageFlags.KeyAgreement);

        Assert.Equal(CardCertificates.Concerns.None,
            CardCertificates.Concern(certificate, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void The_saved_module_list_round_trips_and_an_empty_saved_list_stays_empty()
    {
        var file = TempFile("pkcs11-modules.json");
        Pkcs11ModuleStore.PathOverride = file;
        try
        {
            var modules = new[]
            {
                new Pkcs11Module("D-TRUST", "/Library/cv cryptovision/libcvP11.dylib"),
                new Pkcs11Module("YubiKey", "/opt/homebrew/lib/libykcs11.dylib"),
            };
            Pkcs11ModuleStore.Save(modules);
            Assert.Equal(modules, Pkcs11ModuleStore.Load());

            Pkcs11ModuleStore.Save([]);
            Assert.Empty(Pkcs11ModuleStore.Load());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_module_that_will_not_load_is_logged_as_an_ERROR_once_and_skipped()
    {
        var file = TempFile("pkcs11-modules.json");
        var missing = Path.Combine(Path.GetTempPath(), $"gone-{Guid.NewGuid():N}.dylib");
        var log = new CaptureLogger();
        ApiClientSettings.Logger = log;
        Pkcs11ModuleStore.PathOverride = file;
        try
        {
            Pkcs11ModuleStore.Save([new Pkcs11Module("Broken driver", missing)]);

            var first = Assert.Single(CardModule.LoadConfigured());
            Assert.False(first.Loaded);
            Assert.IsType<FileNotFoundException>(first.Error);
            Assert.Contains("Broken driver", Assert.Single(log.Errors).Message, StringComparison.Ordinal);

            // The failure is remembered: the next card read does not repeat the ERROR.
            Assert.Single(CardModule.LoadConfigured());
            Assert.Single(log.Errors);

            // Editing the module list makes the next load try again.
            Pkcs11ModuleStore.Save([new Pkcs11Module("Broken driver", missing)]);
            CardModule.LoadConfigured();
            Assert.Equal(2, log.Errors.Count);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_library_file_that_is_not_a_PKCS11_module_is_logged_as_an_ERROR()
    {
        var file = TempFile("pkcs11-modules.json");
        var junk = TempFile("not-a-module.dylib");
        var log = new CaptureLogger();
        ApiClientSettings.Logger = log;
        Pkcs11ModuleStore.PathOverride = file;
        try
        {
            File.WriteAllText(junk, "this is not a PKCS#11 library");
            Pkcs11ModuleStore.Save([new Pkcs11Module("Junk", junk)]);

            var entry = Assert.Single(CardModule.LoadConfigured());

            Assert.False(entry.Loaded);
            Assert.NotNull(entry.Error);
            Assert.Contains("Junk", Assert.Single(log.Errors).Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
            File.Delete(junk);
        }
    }

    [Fact]
    public void A_card_dialog_read_uses_the_seam_when_the_reader_is_replaced()
    {
        var certificate = NewCertificate(X509KeyUsageFlags.KeyEncipherment);
        CardCertificates.Reader = _ =>
            [new CardCertificates.Found("Test token", "0001", "Certificate for Key Management", certificate)];

        var read = CardCertificates.ReadConfigured();

        Assert.True(read.Seam);
        Assert.Equal("Test token", Assert.Single(read.Certificates).TokenLabel);
    }

    [Fact]
    public void A_CA_certificate_on_the_card_is_chain_material_not_a_reader_certificate()
    {
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Card Issuing CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        using var leafKey = RSA.Create(2048);
        using var leaf = new CertificateRequest("CN=holder", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMonths(6), [7]);
        var all = new List<CardCertificates.Found>
        {
            new("Card", "0002", "CA", ca),
            new("Card", "0002", "Holder", leaf),
        };

        Assert.Equal("CN=holder", Assert.Single(CardCertificates.Choices(all)).Certificate.Subject);
    }

    [Fact]
    public void A_certificate_reported_by_two_drivers_keeps_the_first_modules_row()
    {
        // The YubiKey shape: libykcs11 and OpenSC enumerate the same certificate, but spell the token serial and
        // label differently, so matching on serial|certificate missed it and listed the key twice (#2843). The
        // configured order decides which driver's row is shown.
        using var certificate = NewCertificate(X509KeyUsageFlags.KeyEncipherment);
        var yubiKey = new CardCertificates.Found("YubiKey PIV #36771502", "36771502", "Certificate for Key Management", certificate)
        {
            ModuleName = "YubiKey",
            ModulePath = "/opt/homebrew/lib/libykcs11.dylib",
        };
        var openSc = yubiKey with
        {
            TokenLabel = "YubiKey PIV",
            TokenSerial = "000036771502",
            ModuleName = "OpenSC",
            ModulePath = "/opt/homebrew/lib/opensc-pkcs11.so",
        };

        Assert.Equal("YubiKey", Assert.Single(CardCertificates.FirstPerCertificate([yubiKey, openSc])).ModuleName);
        Assert.Equal("OpenSC", Assert.Single(CardCertificates.FirstPerCertificate([openSc, yubiKey])).ModuleName);

        // Distinct certificates on the same token are both kept.
        using var second = NewCertificate(X509KeyUsageFlags.DigitalSignature);
        var otherObject = yubiKey with { ObjectLabel = "Certificate for Digital Signature", Certificate = second };
        Assert.Equal(2, CardCertificates.FirstPerCertificate([yubiKey, otherObject]).Count);
    }

    [Fact]
    public void A_token_row_matches_an_enroled_certificate_by_thumbprint_and_prefills_the_token_label()
    {
        using var certificate = NewCertificate(X509KeyUsageFlags.KeyEncipherment);
        var found = new CardCertificates.Found("YubiKey PIV #36771502", "36771502", "Certificate for Key Management", certificate);
        var mine = new List<EnrolledCertificatesClient.Enrolled>
        {
            new("My YubiKey", "01", null, true, "attested", null, "36771502")
            {
                Thumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)),
            },
        };

        var row = SelfEnrolmentDialog.BuildRow(found, [found], mine, DateTimeOffset.UtcNow);

        Assert.True(row.IsEnrolled);
        Assert.False(row.IsUnattestedEnrolment);
        Assert.Equal("YubiKey PIV #36771502", row.KeyNamePrefill);
        Assert.Equal("My YubiKey", row.ExistingLabel);
    }

    [Fact]
    public void An_enroled_but_unattested_key_offers_re_enrol_and_keeps_its_existing_label()
    {
        using var certificate = NewCertificate(X509KeyUsageFlags.KeyEncipherment);
        var found = new CardCertificates.Found("YubiKey PIV #36771502", "36771502", "Certificate for Key Management", certificate);
        var mine = new List<EnrolledCertificatesClient.Enrolled>
        {
            new("Old YubiKey", "01", null, false, "notAttested", null, null)
            {
                Thumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)),
            },
        };

        var row = SelfEnrolmentDialog.BuildRow(found, [found], mine, DateTimeOffset.UtcNow);

        Assert.False(row.IsEnrolled);
        Assert.True(row.IsUnattestedEnrolment);
        Assert.Equal("Old YubiKey", row.ExistingLabel);
    }

    [Fact]
    public void A_revoked_enrolment_leaves_the_token_selectable_as_a_new_key()
    {
        using var certificate = NewCertificate(X509KeyUsageFlags.KeyEncipherment);
        var found = new CardCertificates.Found("YubiKey PIV #36771502", "36771502", "Certificate for Key Management", certificate);
        var mine = new List<EnrolledCertificatesClient.Enrolled>
        {
            new("Revoked key", "01", null, false, "attested", null, "36771502")
            {
                Thumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)),
                RevokedAt = DateTimeOffset.UtcNow.AddDays(-1),
            },
        };

        var row = SelfEnrolmentDialog.BuildRow(found, [found], mine, DateTimeOffset.UtcNow);

        Assert.False(row.IsEnrolled);
        Assert.False(row.IsUnattestedEnrolment);
        Assert.Equal("YubiKey PIV #36771502", row.KeyNamePrefill);
    }

    private static string TempFile(string name)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"alcifra-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, name);
    }

    private sealed class CaptureLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Errors.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private static X509Certificate2 NewCertificate(
        X509KeyUsageFlags? usage, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=card-holder", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (usage is { } flags)
        {
            request.CertificateExtensions.Add(new X509KeyUsageExtension(flags, critical: false));
        }

        return request.CreateSelfSigned(
            notBefore ?? DateTimeOffset.UtcNow.AddDays(-1),
            notAfter ?? DateTimeOffset.UtcNow.AddYears(1));
    }
}

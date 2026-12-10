extern alias BouncyCastleCryptography;

using System.Security.Cryptography;
using System.Text.Json;
using Alcifra.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Alcifra.UnitTests.Storage;

// The signed door's minting half (#2710, slice 5; Encryption Service ADR 0022): the claims carry the reader's enrolled
// certificates, the wrapped DEK and a presigned ciphertext address, signed with Ed25519 as the EXACT bytes the service
// parses. The WIRE NAMES are pinned here because the service's DoorClaims parses them by name — a rename on either side
// is a silent refusal there, so this test is the core's half of the contract.
public class EncryptionDoorTests
{
    [Fact]
    public void A_minted_door_verifies_with_the_public_key_and_carries_the_claims_unchanged()
    {
        {
            var door = new EncryptionDoor(Configuration(), Environment("Development"), NullLogger<EncryptionDoor>.Instance);
            Assert.True(door.Enabled);

            var payload = Payload();
            var parts = door.Mint(payload).Split('.');
            Assert.Equal(2, parts.Length);

            // Verify exactly as the service does: the signature over the payload bytes, with the PUBLIC key.
            var bytes = Base64Url(parts[0]);
            var signature = Base64Url(parts[1]);
            var verifier = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Signers.Ed25519Signer();
            verifier.Init(false, new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.Ed25519PublicKeyParameters(
                Convert.FromBase64String(door.PublicKeyBase64!), 0));
            verifier.BlockUpdate(bytes, 0, bytes.Length);
            Assert.True(verifier.VerifySignature(signature));

            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            Assert.Equal(1, root.GetProperty("v").GetInt32());
            Assert.Equal(payload.Tenant, root.GetProperty("tenant").GetGuid());
            Assert.Equal(payload.User, root.GetProperty("user").GetGuid());
            Assert.Equal(payload.Document, root.GetProperty("document").GetGuid());
            Assert.Equal(payload.Version, root.GetProperty("version").GetGuid());
            Assert.Equal(payload.CiphertextUrl, root.GetProperty("ciphertextUrl").GetString());
            Assert.Equal(payload.KekGeneration, root.GetProperty("kekGeneration").GetString());
            Assert.Equal(payload.WrappedDek, root.GetProperty("wrappedDek").GetString());
            Assert.Equal(payload.InnerContentType, root.GetProperty("innerContentType").GetString());
            Assert.Equal(payload.Certificates.Count, root.GetProperty("certificates").GetArrayLength());
            Assert.True(root.TryGetProperty("exp", out _));
        }
    }

    [Fact]
    public void Without_a_key_or_a_public_url_the_door_is_disabled()
    {
        {
            var withoutKey = new EncryptionDoor(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [EncryptionDoor.PublicUrlSetting] = "https://encryption.example",
                })
                .Build(), Environment("Production"), NullLogger<EncryptionDoor>.Instance);
            Assert.False(withoutKey.Enabled);

            var withoutUrl = new EncryptionDoor(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [EncryptionDoor.PrivateKeySetting] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                })
                .Build(), Environment("Production"), NullLogger<EncryptionDoor>.Instance);
            Assert.False(withoutUrl.Enabled);
        }
    }

    private static IHostEnvironment Environment(string name) => new StubEnvironment { EnvironmentName = name };

    private sealed class StubEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static IConfiguration Configuration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [EncryptionDoor.PublicUrlSetting] = "https://encryption.example/",
            [EncryptionDoor.PrivateKeySetting] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        })
        .Build();

    private static DoorPayload Payload() => new(
        V: 1,
        Tenant: Guid.NewGuid(),
        User: Guid.NewGuid(),
        Document: Guid.NewGuid(),
        Version: Guid.NewGuid(),
        Exp: DateTimeOffset.UtcNow.AddMinutes(2),
        CiphertextUrl: "http://storage.example/tenants/t/2026/x/content?X-Amz-Signature=abc",
        KekGeneration: "kek-v1",
        WrappedDek: Convert.ToBase64String(new byte[344]),
        InnerContentType: "application/pdf",
        InnerContentDisposition: "attachment; filename=\"invoice.pdf\"",
        Certificates: ["-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n"]);

    private static byte[] Base64Url(string value) =>
        Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
}

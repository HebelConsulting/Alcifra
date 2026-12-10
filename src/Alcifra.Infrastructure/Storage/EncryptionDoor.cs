using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Alcifra.Infrastructure.Storage;

/// <summary>
/// Mints the signed door a strict-tier read travels on (#2710, slice 5; Encryption Service ADR 0022): the core is the
/// single authorizer, so it fixes EVERYTHING one read needs into the claims and signs them with an Ed25519 key. The
/// service verifies with the PUBLIC key only, so the internet-facing half holds no minting secret.
/// </summary>
/// <remarks>
/// <para>
/// <b>The claims ARE the authorization</b>: the reader's enrolled certificates, the wrapped DEK and its generation, and
/// a presigned ciphertext address — all resolved here, at mint time, by the code that already answers those questions
/// for the core-mediated read. The service accepts no certificate from the caller, so a leaked door yields only
/// ciphertext for the enrolled keys, exactly like a presigned URL.
/// </para>
/// <para>
/// The private key is <c>Encryption:Door:PrivateKey</c> (base64 of the 32-octet Ed25519 seed), sourced from OpenBao
/// when configured. Without it the door is DISABLED outside Development — and the readiness gate refuses that
/// combination rather than run a strict tier without a data plane. In Development a fixed, derived key is used so the
/// compose stack works out of the box; that derivation is a dev-grade setting like any other.
/// </para>
/// </remarks>
public sealed class EncryptionDoor
{
    /// <summary>Where the client-reachable base address of the encryption service lives; unset, doors are disabled.</summary>
    public const string PublicUrlSetting = "Encryption:ServicePublicUrl";

    /// <summary>Where the Ed25519 minting seed lives (base64, 32 octets); OpenBao-sourced when configured.</summary>
    public const string PrivateKeySetting = "Encryption:Door:PrivateKey";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Ed25519PrivateKeyParameters? _key;

    public EncryptionDoor(IConfiguration configuration, IHostEnvironment environment, ILogger<EncryptionDoor> logger)
    {
        ServicePublicUrl = configuration[PublicUrlSetting] is { Length: > 0 } url ? url.TrimEnd('/') : null;

        if (configuration[PrivateKeySetting] is { Length: > 0 } seed)
        {
            _key = new Ed25519PrivateKeyParameters(Convert.FromBase64String(seed), 0);
        }
        else if (environment.IsDevelopment())
        {
            // DEV ONLY: a fixed seed so the compose stack and the tests work with no configuration. Not a secret and
            // never usable outside Development — the readiness gate refuses it there.
            _key = new Ed25519PrivateKeyParameters(SHA256.HashData("alcifra-development-door-key"u8.ToArray()), 0);
            logger.LogWarning("The encryption door uses the DEVELOPMENT signing key: Encryption:Door:PrivateKey is not set.");
        }
        else
        {
            logger.LogWarning(
                "The encryption door is disabled: Encryption:Door:PrivateKey is not set, so no strict-tier read can "
                + "travel on a signed door. Configure the Ed25519 seed (OpenBao-sourced) and Encryption:ServicePublicUrl.");
        }
    }

    /// <summary>The client-reachable service address the door is presented to; null when unset.</summary>
    public string? ServicePublicUrl { get; }

    /// <summary>Whether doors can be minted here: a signing key AND a public service address.</summary>
    public bool Enabled => _key is not null && ServicePublicUrl is { Length: > 0 };

    /// <summary>The installation's PUBLIC key, base64 — what the service's <c>Door:PublicKey</c> must be set to.</summary>
    public string? PublicKeyBase64 => _key?.GeneratePublicKey() is { } key ? Convert.ToBase64String(key.GetEncoded()) : null;

    /// <summary>Signs the payload: the bytes serialized here are the bytes signed and the bytes the service parses.</summary>
    /// <exception cref="InvalidOperationException">Doors are disabled (no key).</exception>
    public string Mint(DoorPayload payload)
    {
        var key = _key ?? throw new InvalidOperationException("The encryption door has no signing key configured.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(bytes, 0, bytes.Length);
        return $"{Base64Url(bytes)}.{Base64Url(signer.GenerateSignature())}";
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// One door's claims — the wire shape the service's <c>DoorClaims</c> parses (#2710, slice 5). The property names are
/// the contract; keep the two records in step.
/// </summary>
public sealed record DoorPayload(
    int V,
    Guid Tenant,
    Guid User,
    Guid Document,
    Guid Version,
    DateTimeOffset Exp,
    string CiphertextUrl,
    string KekGeneration,
    string WrappedDek,
    string? InnerContentType,
    string? InnerContentDisposition,
    IReadOnlyList<string> Certificates);

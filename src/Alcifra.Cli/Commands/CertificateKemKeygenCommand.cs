using System.ComponentModel;
using Alcifra.ApiClient;
using Alcifra.Cli.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class CertificateKemKeygenSettings : CommandSettings
{
    [CommandOption("--out <file>")]
    [Description("Where to write the key. It holds the private halves: the file is created owner-only and nothing about it is printed.")]
    public required string Out { get; init; }
}

/// <summary>
/// Generates a software composite reader key (#2710, slice 4): ML-KEM-768 and P-256, both in software, stored as the
/// typed key file <c>certificates enrol --kem-key</c> issues a certificate for. Its SubjectPublicKeyInfo is printed —
/// public data — so an administrator can see what the authority will be asked to sign.
/// </summary>
public sealed class CertificateKemKeygenCommand(ILogger<CertificateKemKeygenCommand> logger) : Command<CertificateKemKeygenSettings>
{
    protected override int Execute(CommandContext context, CertificateKemKeygenSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Out is not { Length: > 0 } path)
        {
            throw new CliException("--out names where the key is written.");
        }

        if (File.Exists(path))
        {
            // Never overwrite a key: the old private halves would be gone and every certificate issued for them unopenable.
            throw new CliException($"{path} already exists; a key is never overwritten.");
        }

        using var key = SoftwareCompositeKey.Generate();
        key.Save(path);
        logger.LogInformation(
            "Wrote a composite reader key to {Path} (ML-KEM-768 + P-256). Next: alcifra certificates enrol --kem-key {Path} --ca <url> --ca-secret-env <variable> --holder <email>.",
            path, path);
        logger.LogInformation("Its SubjectPublicKeyInfo (public): {Spki}", Convert.ToBase64String(key.SpkiDer));
        return 0;
    }
}

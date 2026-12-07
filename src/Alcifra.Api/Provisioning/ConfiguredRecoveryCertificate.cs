using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Alcifra.Api.Provisioning;

/// <summary>
/// The recovery certificate a SETUP hands an in-process seeder (ADR 1142): <c>&lt;Section&gt;:RecoveryCertificatePath</c>
/// names a PEM file the deployment mounts — the kiosk's reset generates it beside the installation — and the tenant is
/// created with it. Null when the key is absent or the file missing, which leaves the tenant without one (every offline
/// export refused until an administrator sets it), exactly as before this existed.
/// </summary>
public static class ConfiguredRecoveryCertificate
{
    public static string? Read(IServiceProvider services, string section)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        return configuration[$"{section}:RecoveryCertificatePath"] is { Length: > 0 } path && File.Exists(path)
            ? File.ReadAllText(path)
            : null;
    }
}

using Microsoft.AspNetCore.Http;
using Alcifra.Api.Errors.Exceptions.PasswordStores;

namespace Alcifra.Api.PasswordStores;

/// <summary>
/// Refuses a password entry that names THIS installation as its site (#2716): the vault would be locked behind the
/// very credential it holds — a person locked out could not reach it. The check reads the PLAIN <c>Site</c> index
/// field (the URL slot's host, derived by the sealing client, ADR 0973), never the sealed secret.
/// </summary>
/// <remarks>
/// <para>
/// "This installation" is the current request's host plus <c>Installation:SelfHosts</c> — the aliases a deployment is
/// reached under (a LAN proxy, a split network, ADR 0213, a renamed domain). Host-only, lowercased, trailing dots and
/// ports ignored.
/// </para>
/// <para>
/// The ban is on the MATERIAL, not its owner: an administrator filing a colleague's sign-in for this installation is
/// the same lock-out circle, and there is no override (owner decisions 2026-12-09). Every door a save can take ends
/// here: the editors, the browser extension's save and the phone's autofill all file the entry with its Site.
/// </para>
/// </remarks>
public sealed class PasswordSelfHostGuard(IConfiguration configuration, IHttpContextAccessor httpContextAccessor)
{
    /// <summary>Throws <see cref="PasswordForThisInstallationException"/> when the entry's site names this installation.</summary>
    public void Refuse(PasswordIndex? index)
    {
        if (index?.Site is { Length: > 0 } site && IsSelfHost(site))
        {
            throw new PasswordForThisInstallationException();
        }
    }

    private bool IsSelfHost(string site)
    {
        var host = Normalize(site);
        if (host.Length == 0)
        {
            return false;
        }

        var requestHost = Normalize(httpContextAccessor.HttpContext?.Request.Host.Host);
        return (requestHost.Length > 0 && requestHost == host) || Aliases().Contains(host);
    }

    private HashSet<string> Aliases() =>
        [.. (configuration.GetSection("Installation:SelfHosts").Get<string[]>() ?? []).Select(Normalize).Where(host => host.Length > 0)];

    private static string Normalize(string? value) =>
        value is null ? string.Empty : value.Trim().TrimEnd('.').ToLowerInvariant();
}

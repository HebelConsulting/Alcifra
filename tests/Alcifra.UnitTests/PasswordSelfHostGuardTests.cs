using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Alcifra.Api.Errors.Exceptions.PasswordStores;
using Alcifra.Api.PasswordStores;

namespace Alcifra.UnitTests;

// #2716 (owner decisions 2026-12-09): a password entry must never carry the sign-in credential OF THIS INSTALLATION —
// the vault would be locked behind the key it holds. The check reads the plain Site index field (ADR 0973), compares
// host-only and lowercased against the request host plus Installation:SelfHosts aliases, and refuses for ANY account's
// material with no override.
public class PasswordSelfHostGuardTests
{
    private static PasswordSelfHostGuard Guard(string? requestHost, params string[] aliases)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(aliases.Select((alias, index) => new KeyValuePair<string, string?>($"Installation:SelfHosts:{index}", alias)))
            .Build();
        var httpContext = new DefaultHttpContext();
        if (requestHost is not null)
        {
            httpContext.Request.Host = new HostString(requestHost);
        }

        return new PasswordSelfHostGuard(configuration, new HttpContextAccessor { HttpContext = requestHost is null ? null : httpContext });
    }

    private static PasswordIndex Entry(string? site) => new() { Site = site };

    [Fact]
    public void The_request_host_is_this_installation() =>
        Assert.Throws<PasswordForThisInstallationException>(() => Guard("demo.alcifra.dev").Refuse(Entry("demo.alcifra.dev")));

    [Fact]
    public void The_comparison_is_case_insensitive_and_ignores_a_trailing_dot() =>
        Assert.Throws<PasswordForThisInstallationException>(() => Guard("demo.alcifra.dev").Refuse(Entry("DEMO.Alcifra.DEV.")));

    [Fact]
    public void A_configured_alias_is_this_installation() =>
        Assert.Throws<PasswordForThisInstallationException>(() =>
            Guard("demo.alcifra.dev", "archiv.example.lan").Refuse(Entry("archiv.example.lan")));

    [Fact]
    public void Another_site_passes()
    {
        Guard("demo.alcifra.dev", "archiv.example.lan").Refuse(Entry("github.com"));
        Guard("demo.alcifra.dev").Refuse(Entry("example.org"));
    }

    [Fact]
    public void An_empty_or_missing_site_passes()
    {
        Guard("demo.alcifra.dev").Refuse(Entry(null));
        Guard("demo.alcifra.dev").Refuse(Entry(string.Empty));
        Guard("demo.alcifra.dev").Refuse(index: null);
    }
}

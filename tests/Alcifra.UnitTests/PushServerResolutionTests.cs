using Alcifra.Api.Controllers;

namespace Alcifra.UnitTests;

// The push offer's server (owner decision 2026-12-05, #2615): the tenant's override, else the platform default, else the
// installation's deployment config; empty at every level offers none (the phone then offers no push, as before).
public sealed class PushServerResolutionTests
{
    [Fact]
    public void The_tenants_own_server_wins() =>
        Assert.Equal("https://tenant.example", PhonePushOptions.Resolve("https://tenant.example", "https://platform.example", "https://config.example"));

    [Fact]
    public void Without_one_the_platforms_default_answers() =>
        Assert.Equal("https://platform.example", PhonePushOptions.Resolve(null, "https://platform.example", "https://config.example"));

    [Fact]
    public void Without_either_the_deployment_config_answers() =>
        Assert.Equal("https://config.example", PhonePushOptions.Resolve(null, null, "https://config.example"));

    [Fact]
    public void Empty_values_inherit_rather_than_override() =>
        Assert.Equal("https://config.example", PhonePushOptions.Resolve(string.Empty, "  ", "https://config.example"));

    [Fact]
    public void Nothing_anywhere_offers_none() =>
        Assert.Null(PhonePushOptions.Resolve(null, string.Empty, null));
}

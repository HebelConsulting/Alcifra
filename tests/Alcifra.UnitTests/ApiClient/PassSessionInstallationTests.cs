using Alcifra.Pass;
using Alcifra.Pass.Infrastructure;

namespace Alcifra.UnitTests.ApiClient;

// A command's --url used to be silently dropped (apass had no such option): the machine's saved session won, and the
// resulting 401 told the user to log in to the installation they had NOT named (owner report, 2026-12-02). A named URL
// that the session does not match is now refused up front, naming both installations and the login that fixes it.
[Collection(ApiClientSettingsCollection.Name)]
public sealed class PassSessionInstallationTests : ApiClientSettingsTest
{
    private readonly Dictionary<string, string?> _saved = new[] { Session.UrlVariable, Session.TokenVariable }
        .ToDictionary(name => name, Environment.GetEnvironmentVariable);

    [Fact]
    public void A_named_installation_that_the_session_does_not_match_is_refused_with_the_login()
    {
        Environment.SetEnvironmentVariable(Session.UrlVariable, "https://demo.alcifra.dev");
        Environment.SetEnvironmentVariable(Session.TokenVariable, "demo-token");

        var refusal = Assert.Throws<PassException>(() => Session.FromEnvironment(url: "https://get.alcifra.com"));

        Assert.Contains("Not signed in to https://get.alcifra.com", refusal.Message);
        Assert.Contains("the active one is https://demo.alcifra.dev", refusal.Message);
        Assert.Contains("they override the saved session", refusal.Message);
        Assert.Contains("apass login --url https://get.alcifra.com", refusal.Message);
    }

    [Theory]
    [InlineData("https://archive.example")]
    [InlineData("https://archive.example/")]
    [InlineData("HTTPS://ARCHIVE.EXAMPLE")]
    public void A_named_installation_that_matches_the_session_proceeds(string named)
    {
        Environment.SetEnvironmentVariable(Session.UrlVariable, "https://archive.example");
        Environment.SetEnvironmentVariable(Session.TokenVariable, "test-token");

        using var session = Session.FromEnvironment(url: named);

        Assert.Equal("https://archive.example", session.Url);
    }

    [Fact]
    public void A_named_installation_with_no_session_anywhere_names_that_installation()
    {
        Environment.SetEnvironmentVariable(Session.UrlVariable, null);
        Environment.SetEnvironmentVariable(Session.TokenVariable, null);

        var refusal = Assert.Throws<PassException>(() => Session.FromEnvironment(url: "https://get.alcifra.com"));

        Assert.Contains("apass login --url https://get.alcifra.com", refusal.Message);
    }

    public override void Dispose()
    {
        foreach (var (name, value) in _saved)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        base.Dispose();
    }
}

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Alcifra.Api.Notifications;

namespace Alcifra.UnitTests.Notifications;

// The vendor push relay (owner decision 2026-12-05, core #2616): off unless enabled, only issued installations pass, the
// rate brakes a runaway, and Apple's own status and reason travel back so the calling installation acts as it would have
// acted directly. The APNs client signs with a key generated here, and a recording handler stands in for Apple.
public sealed class PushRelayTests
{
    private sealed class Recording : HttpMessageHandler
    {
        public List<(string Url, string Topic, string Body)> Sent { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = "{}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.RequestUri!.ToString(),
                request.Headers.TryGetValues("apns-topic", out var topic) ? string.Join(",", topic) : string.Empty,
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        }
    }

    // A factory hands out a FRESH client each call (the relay disposes what it is given, as the real factory expects);
    // the recording handler is shared, so every call is still seen.
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static ApnsClient Client() =>
        new(new ApnsOptions
        {
            KeyId = "ABCD123456",
            TeamId = "TEAM123456",
            PrivateKeyPem = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem(),
        }, TimeProvider.System);

    private static (PushRelay Relay, Recording Apple) Relay(bool enabled = true, string credentials = """{"acme":"s3cret"}""")
    {
        var apple = new Recording();
        var relay = new PushRelay(
            Options.Create(new PushRelayOptions { Enabled = enabled, CredentialsJson = credentials }),
            Client(), new Factory(apple), NullLogger<PushRelay>.Instance);
        return (relay, apple);
    }

    private static PushRelayRequest One() =>
        new("a-device-token", "production", "com.alcifra.mobile", """{"id":"0b6f0d3e-0000-0000-0000-000000000000"}""");

    [Fact]
    public async Task Off_the_address_does_not_exist() =>
        Assert.Equal((404, (string?)null), await Relay(enabled: false).Relay.ForwardAsync("acme", "s3cret", One(), default));

    [Theory]
    [InlineData("acme", "wrong")]
    [InlineData("acme", null)]
    [InlineData("other", "s3cret")]
    [InlineData(null, "s3cret")]
    public async Task An_unissued_installation_or_a_wrong_credential_is_refused(string? installation, string? credential) =>
        Assert.Equal((401, "InvalidRelayToken"), await Relay().Relay.ForwardAsync(installation, credential, One(), default));

    [Fact]
    public async Task A_body_without_its_pieces_is_a_bad_request() =>
        Assert.Equal((400, "BadRequest"),
            await Relay().Relay.ForwardAsync("acme", "s3cret", One() with { Payload = null }, default));

    [Fact]
    public async Task An_unknown_environment_is_refused() =>
        Assert.Equal((400, "BadEnvironment"),
            await Relay().Relay.ForwardAsync("acme", "s3cret", One() with { Environment = "whatever" }, default));

    [Fact]
    public async Task An_issued_installation_is_forwarded_with_the_vendor_key_and_the_payload_as_given()
    {
        var (relay, apple) = Relay();

        Assert.Equal((200, (string?)null), await relay.ForwardAsync("acme", "s3cret", One(), default));

        var sent = Assert.Single(apple.Sent);
        Assert.Equal("https://api.push.apple.com/3/device/a-device-token", sent.Url);
        Assert.Equal("com.alcifra.mobile", sent.Topic);
        Assert.Contains("0b6f0d3e", sent.Body, StringComparison.Ordinal);   // the installation's payload, forwarded verbatim
    }

    [Fact]
    public async Task Apples_refusal_travels_back_with_its_reason()
    {
        var (relay, apple) = Relay();
        apple.Status = HttpStatusCode.Gone;
        apple.Body = """{"reason":"BadDeviceToken"}""";

        Assert.Equal((410, "BadDeviceToken"), await relay.ForwardAsync("acme", "s3cret", One(), default));
    }

    [Fact]
    public async Task The_rate_brakes_a_runaway_installation()
    {
        var (relay, _) = Relay();
        for (var i = 0; i < PushRelay.PerMinutePerInstallation; i++)
        {
            Assert.Equal(200, (await relay.ForwardAsync("acme", "s3cret", One(), default)).Status);
        }

        Assert.Equal((429, "RateLimited"), await relay.ForwardAsync("acme", "s3cret", One(), default));
    }

    [Fact]
    public void The_credentials_parse_once_and_a_malformed_set_accepts_nobody()
    {
        var options = new PushRelayOptions { CredentialsJson = """{"acme":"s3cret"}""" };
        Assert.Equal("s3cret", options.Credentials["acme"]);

        var malformed = new PushRelayOptions { CredentialsJson = "not json" };
        Assert.Empty(malformed.Credentials);
    }

    [Fact]
    public void The_relay_pair_is_all_three_or_refused_as_half()
    {
        Assert.False(new ApnsOptions { RelayUrl = "https://relay.example/api/push-relay" }.UsesRelay);
        Assert.True(new ApnsOptions
        {
            RelayUrl = "https://relay.example/api/push-relay",
            RelayInstallation = "acme",
            RelayToken = "s3cret",
        }.UsesRelay);
        Assert.True(new ApnsOptions { RelayUrl = "https://relay.example" }.IsRelayPartlyConfigured);
        Assert.False(new ApnsOptions
        {
            RelayUrl = "https://relay.example",
            RelayInstallation = "acme",
            RelayToken = "s3cret",
        }.IsRelayPartlyConfigured);
        // A local key wins over the relay: no installation sends both ways.
        Assert.False(new ApnsOptions
        {
            KeyId = "A",
            TeamId = "B",
            PrivateKeyPem = "C",
            RelayUrl = "https://relay.example",
            RelayInstallation = "acme",
            RelayToken = "s3cret",
        }.UsesRelay);
    }
}

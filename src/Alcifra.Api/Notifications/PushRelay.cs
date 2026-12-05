using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Alcifra.Api.Notifications;

/// <summary>
/// The VENDOR relay's work (owner decision 2026-12-05, core #2616): validate the calling installation, keep its rate,
/// and forward its id-only push to Apple with the vendor team's key. The controller is a shell over this.
/// </summary>
/// <remarks>
/// <para>
/// <b>Declared, not hidden</b>: the relay sees which device tokens are woken — opaque, but correlatable per installation.
/// That is why an installation chooses it (or runs its own key, which is the white-label path), and why the vendor docs
/// present both. Nothing of a device token or topic is ever logged.
/// </para>
/// <para><b>What it forwards is what it was given</b>: the payload was built by the installation (id only, ADR 0919); the
/// relay does not read it, add to it or keep it.</para>
/// </remarks>
public sealed class PushRelay(
    IOptions<PushRelayOptions> relayOptions,
    ApnsClient apns,
    IHttpClientFactory httpClients,
    ILogger<PushRelay> logger)
{
    /// <summary>Each installation's ceiling: a phone push per notification, far below this in honest use.</summary>
    public const int PerMinutePerInstallation = 120;

    private readonly ConcurrentDictionary<string, (DateTimeOffset Start, int Count)> _rates = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset Start, int Count)> _refusals = new();

    /// <summary>One installation's forward. The status is Apple's (so the caller acts exactly as the direct path would),
    /// or the relay's own 401/429/404 refusal.</summary>
    public async Task<(int Status, string? Reason)> ForwardAsync(
        string? installation, string? credential, PushRelayRequest request, CancellationToken cancellationToken)
    {
        var options = relayOptions.Value;
        if (!options.Enabled)
        {
            return (404, null);   // off: the address does not exist
        }

        if (credential is null || !Matches(options, installation, credential))
        {
            // A refusal named once per minute per address, not per call (a misconfigured installation retries): says why,
            // never the credential (ADR 0886).
            if (FirstRefusal("auth", installation))
            {
                logger.LogWarning("The vendor push relay refused a call from installation {Installation}: its credential is not valid", installation ?? "(unnamed)");
            }

            return (401, "InvalidRelayToken");
        }

        if (request.DeviceToken is not { Length: > 0 } || request.Topic is not { Length: > 0 } || request.Payload is not { Length: > 0 })
        {
            return (400, "BadRequest");
        }

        if (request.Environment is not ("sandbox" or "production"))
        {
            return (400, "BadEnvironment");
        }

        if (!WithinRate(installation!))
        {
            if (FirstRefusal("rate", installation))
            {
                logger.LogWarning("The vendor push relay refused installation {Installation}: above {Ceiling} pushes a minute", installation, PerMinutePerInstallation);
            }

            return (429, "RateLimited");
        }

        using var http = httpClients.CreateClient(ApnsClient.HttpClientName);
        http.Timeout = TimeSpan.FromSeconds(10);
        var (outcome, status, reason) = await apns.ForwardAsync(
            http, request.DeviceToken, request.Environment, request.Topic, request.Payload, cancellationToken);
        if (outcome is not ApnsClient.Outcome.Delivered)
        {
            // Names the installation and Apple's answer; never the device token, which identifies a device.
            logger.LogWarning("The vendor push relay's forward for installation {Installation} was refused with {Status} {Reason}", installation, status, reason);
        }
        else
        {
            logger.LogDebug("The vendor push relay forwarded one push for installation {Installation}", installation);
        }

        return (status, reason);
    }

    private static bool Matches(PushRelayOptions options, string? installation, string credential) =>
        installation is { Length: > 0 }
        && options.Credentials.TryGetValue(installation, out var expected)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(credential));

    // A sliding one-minute window per installation: enough for an honest burst, a brake on a runaway one.
    private bool WithinRate(string installation)
    {
        var now = DateTimeOffset.UtcNow;
        var window = _rates.AddOrUpdate(
            installation,
            _ => (now, 1),
            (_, current) => now - current.Start >= TimeSpan.FromMinutes(1) ? (now, 1) : (current.Start, current.Count + 1));
        return window.Count <= PerMinutePerInstallation;
    }

    // One warning a minute per refusal kind and installation: true when this refusal is the first of its window.
    private bool FirstRefusal(string kind, string? installation)
    {
        var key = $"{kind}:{installation}";
        var now = DateTimeOffset.UtcNow;
        var previous = _refusals.AddOrUpdate(
            key,
            _ => (now, 1),
            (_, current) => now - current.Start >= TimeSpan.FromMinutes(1) ? (now, 1) : (current.Start, current.Count + 1));
        return previous.Count == 1;
    }
}

/// <summary>What an installation sends the relay: the registration's device token, its environment, the app's topic and
/// the id-only payload the installation itself built.</summary>
public sealed record PushRelayRequest(string? DeviceToken, string? Environment, string? Topic, string? Payload);

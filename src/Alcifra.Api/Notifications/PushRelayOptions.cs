using System.Text.Json;

namespace Alcifra.Api.Notifications;

/// <summary>
/// The VENDOR side of the phone push relay (owner decision 2026-12-05, core #2616): the installation that runs the
/// official app's APNs pushes. OFF unless enabled — an installation that never hosts such pushes is not a relay — and it
/// accepts only the installations it issued a credential to. The credentials arrive from OpenBao
/// (<c>alcifra/push-relay</c>, the <c>credentials</c> field: a JSON object of installation id to secret), never from code.
/// </summary>
public sealed class PushRelayOptions
{
    public const string SectionName = "PushRelay";

    /// <summary>Whether the relay answers at all; off, its address does not exist.</summary>
    public bool Enabled { get; set; }

    /// <summary>Installation id to credential, as a JSON object; a secret (ADR 0886), never logged.</summary>
    public string? CredentialsJson { get; set; }

    private IReadOnlyDictionary<string, string>? _credentials;
    private string? _parsedFrom;

    /// <summary>The accepted installations, parsed once per value; a malformed set accepts nobody.</summary>
    public IReadOnlyDictionary<string, string> Credentials
    {
        get
        {
            if (ReferenceEquals(_parsedFrom, CredentialsJson) && _credentials is not null)
            {
                return _credentials;
            }

            _parsedFrom = CredentialsJson;
            try
            {
                _credentials = JsonSerializer.Deserialize<Dictionary<string, string>>(CredentialsJson ?? "{}") ?? [];
            }
            catch (JsonException)
            {
                _credentials = new Dictionary<string, string>();
            }

            return _credentials;
        }
    }
}

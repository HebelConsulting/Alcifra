using System.Text;

namespace Alcifra.Presentation;

/// <summary>Where a device reaches the installation, as a configuration profile names it.</summary>
/// <param name="ImapHost">IMAP's published host; null when the installation offers no mail.</param>
/// <param name="ImapPort">The port a mail client uses: the TLS port where there is one.</param>
/// <param name="OutgoingHost">The outgoing server a mail account names (port 25, no sign-in).</param>
/// <param name="WebHost">The web address's host, which CalDAV and CardDAV share.</param>
public sealed record ProfileServers(string? ImapHost, int ImapPort, bool ImapTls, string OutgoingHost, string WebHost, int WebPort, bool WebTls);

/// <summary>
/// The configuration profile that sets up a device's mail, calendars and contacts in one tap (#1970, owner 2026-10-29),
/// built in ONE place for the server's hand-over and the clients' demo profile (owner, 2026-11-02):
/// one account per protocol the device's switches open. Files (WebDAV) has no profile payload; it is shown as an
/// address instead.
/// </summary>
/// <remarks>
/// The password is IN the profile, which is why it is only ever stored sealed and served once. Every value is XML
/// escaped: a device or user name is the user's own text.
/// </remarks>
public static class ConfigurationProfile
{
    public const string ContentType = "application/x-apple-aspen-config";

    /// <param name="ingestCertificatePem">
    /// The tenant's mail-in certificate (ADR 0820), carried where the device reaches mail, so composing TO the archive's
    /// ingest address offers encryption with no setup: iOS consults profile-installed certificates for S/MIME recipient
    /// lookup. It rode the retired self-service identity's profile before (#1970 slice 4).
    /// </param>
    /// <param name="productName">The product's name as the reader sees it, which titles the accounts.</param>
    public static string Build(
        Guid deviceId, string deviceName, string productName, string email, string password, bool mail, bool calendars, bool contacts,
        ProfileServers servers, string? ingestCertificatePem = null, IReadOnlyList<ExtraPayload>? extra = null)
    {
        var payloads = new List<PlistValue>();
        // What a module adds (ABI 1.27, ADR 1036): wrapped like the core's own payloads, so a module writes none of the
        // Payload* keys and its UUIDs are the core's. The body is re-read through an XmlReader (PlistXmlFragment), so a
        // malformed body fails here instead of producing a broken profile.
        foreach (var payload in extra ?? [])
        {
            payloads.Add(new PayloadDict
            {
                Type = payload.Type,
                DisplayName = payload.DisplayName,
                Identifier = $"{WireNames.DeviceProfileIdentifierPrefix}.{deviceId}.{payload.Part}",
                Uuid = Uuid(deviceId, payload.Part),
                RawBody = payload.BodyXml,
            });
        }

        if (mail && servers.ImapHost is not null)
        {
            payloads.Add(Payload("com.apple.mail.managed", deviceId, "mail", $"{deviceName}: mail", [
                ("EmailAccountType", "EmailTypeIMAP"),
                ("EmailAccountDescription", $"{productName} ({deviceName})"),
                ("EmailAddress", email),
                ("IncomingMailServerHostName", servers.ImapHost),
                ("IncomingMailServerPortNumber", servers.ImapPort),
                ("IncomingMailServerUseSSL", servers.ImapTls),
                ("IncomingMailServerAuthentication", "EmailAuthPassword"),
                ("IncomingMailServerUsername", email),
                ("IncomingPassword", password),
                ("OutgoingMailServerHostName", servers.OutgoingHost),
                ("OutgoingMailServerPortNumber", 25),
                ("OutgoingMailServerUseSSL", false),
                ("OutgoingMailServerAuthentication", "EmailAuthNone"),
                ("OutgoingMailServerUsername", email),
            ]));
        }

        if (mail && servers.ImapHost is not null && ingestCertificatePem is { Length: > 0 })
        {
            using var ingest = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(ingestCertificatePem);
            payloads.Add(new PayloadDict
            {
                Type = "com.apple.security.root",
                DisplayName = $"{productName} mail-in certificate",
                Identifier = $"{WireNames.DeviceProfileIdentifierPrefix}.{deviceId}.ingest",
                Uuid = Uuid(deviceId, "ingest"),
                Body = [("PayloadContent", new PlistData(ingest.RawData))],
            });
        }

        if (calendars)
        {
            payloads.Add(Payload("com.apple.caldav.account", deviceId, "caldav", $"{deviceName}: calendars", [
                ("CalDAVAccountDescription", $"{productName} ({deviceName})"),
                ("CalDAVHostName", servers.WebHost),
                ("CalDAVPort", servers.WebPort),
                ("CalDAVUseSSL", servers.WebTls),
                ("CalDAVUsername", email),
                ("CalDAVPassword", password),
            ]));
        }

        if (contacts)
        {
            payloads.Add(Payload("com.apple.carddav.account", deviceId, "carddav", $"{deviceName}: contacts", [
                ("CardDAVAccountDescription", $"{productName} ({deviceName})"),
                ("CardDAVHostName", servers.WebHost),
                ("CardDAVPort", servers.WebPort),
                ("CardDAVUseSSL", servers.WebTls),
                ("CardDAVUsername", email),
                ("CardDAVPassword", password),
            ]));
        }

        return PlistXml.Document(new PlistDict()
            .Add("PayloadContent", new PlistArray(payloads))
            .Add("PayloadDisplayName", $"{productName}: {deviceName}")
            .Add("PayloadIdentifier", $"{WireNames.DeviceProfileIdentifierPrefix}.{deviceId}")
            .Add("PayloadType", "Configuration")
            .Add("PayloadUUID", Uuid(deviceId, "profile"))
            .Add("PayloadVersion", 1));
    }

    // One of the core's own payloads: its body as typed plist values, then the five Payload* keys (PayloadDict).
    private static PayloadDict Payload(string type, Guid deviceId, string part, string displayName, (string Key, PlistValue Value)[] body) =>
        new()
        {
            Type = type,
            DisplayName = displayName,
            Identifier = $"{WireNames.DeviceProfileIdentifierPrefix}.{deviceId}.{part}",
            Uuid = Uuid(deviceId, part),
            Body = body,
        };

    /// <summary>The UUID of a device's payload part: stable per device and part, so installing a device's profile
    /// again replaces it rather than adding a second, and a payload can reference another's.</summary>
    public static string PayloadUuid(Guid deviceId, string part) => Uuid(deviceId, part);

    // Stable per device and part, so installing a device's profile again replaces it rather than adding a second.
    private static string Uuid(Guid deviceId, string part) =>
        new Guid(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{deviceId}:{part}"))[..16]).ToString().ToUpperInvariant();
}

/// <summary>A payload a module adds to a device's profile (ABI 1.27, ADR 1036): the core wraps its body with the
/// Payload* keys. The body is the payload's own keys as plist XML elements.</summary>
public sealed record ExtraPayload(string Type, string Part, string DisplayName, string BodyXml);

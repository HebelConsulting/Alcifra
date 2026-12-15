using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Alcifra.ApiClient;

namespace Alcifra.DesktopClient.Services;

// A Alcifra server the desktop client can connect to (ADR "Desktop server configuration") — a display name
// + the API-root URL (the base the client talks to; carries any reverse-proxy path prefix, e.g.
// https://host/simplarchive). The user maintains these via the Ctrl/Cmd+P server manager.
//
// Deliberately NOT called a tenant. A Alcifra server is itself multi-tenant: one installation hosts many
// tenants, and which tenant the session belongs to is resolved *after* login, from the account signing in. What
// the user picks here is the installation — a base URL. Calling it a tenant made the word mean two different
// things in one product, and put the wrong one on the first screen a newcomer sees (issue #417).
//
// Since the profiles rework (owner interview 2026-12-14/15) the store keeps TWO first-class records:
//  - a SERVER record (id, name, address, theme, environment, cached archive signing keys) — one server may back
//    several profiles (e.g. two accounts on one installation), and it is maintained in its own list dialog;
//  - a PROFILE record (id, profile name, username, server id) — what the logon window's picker shows.
// The old single "ServerProfile" (server + account in one row) is migrated SILENTLY on load: each old row
// becomes a Server and a Profile of the same name (Theme/Environment/ArchiveSigningKeysPem move to the Server,
// Username stays on the Profile), and LastServer becomes LastProfile. The legacy global LastUsername still seeds
// the last-used profile once, as it did before.
public sealed class ServerRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public string ApiRootUrl { get; set; } = string.Empty;

    // The style this server wears (ADR 0578) — an id from ThemeCatalog, or null/"default" for the shipped
    // design. Per SERVER rather than per application, so connecting to a customer's server shows their colours;
    // an id that no longer resolves falls back to the shipped design without complaint.
    public string? Theme { get; set; }

    // Which environment this server IS — an id from EnvironmentLevels ("production"/"integration"/
    // "development"), or empty for none, which is the default and stays the norm: this is a support affordance
    // for people who administer several deployments, and a single-deployment user should never see it (#501).
    // Empty or unrecognised simply shows no banner, same posture as a missing Theme.
    public string Environment { get; set; } = string.Empty;

    // This installation's public .alcifra signing certificates (ADR 0961), as PEM, refreshed at sign-in from the
    // root's `archiveSigningKeys` rel. Cached HERE because opening an archive must verify its cover with no server
    // in reach (owner, 2026-12-03): the server is the one place a later offline run can read them from.
    public List<string> ArchiveSigningKeysPem { get; set; } = [];
}

// A named sign-in profile: what the logon window's picker lists. The profile's Username is the account it signs
// in as (the login_hint binding stays, ADR 0930/#1774): another account is an edited profile or a new one.
public sealed class ProfileRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    // The account last signed in to THIS profile — the phone's model (a profile is server + user), which presets
    // the login_hint when the profile is chosen. Null until the first successful sign-in or a hand edit.
    public string? Username { get; set; }

    // The Server record this profile signs in to. A server may back several profiles.
    public Guid ServerId { get; set; }
}

// The persisted configuration: the Server records, the Profiles that point at them, and the last-chosen profile
// (remembered across runs by its stable id — renaming the profile keeps the choice).
public sealed class ServerConfig
{
    public List<ServerRecord> Servers { get; set; } = [];
    public List<ProfileRecord> Profiles { get; set; } = [];
    public Guid? LastProfile { get; set; }
    public string? LastLanguage { get; set; }
}

// Reads/writes the server configuration as JSON in the user's app-data directory (mirrors LayoutSettingsStore).
// All IO is best-effort — a missing/unreadable file yields an empty config, and a failed write is swallowed.
public static class ServerProfileStore
{
    private static string FilePath => Path.Combine(
        DesktopPaths.AppData,
        "servers.json");

    // Overridable so a test can point at a throwaway file instead of the real app-data path.
    public static string? PathOverride { get; set; }

    private static string Path_ => PathOverride ?? FilePath;

    /// <summary>The server a profile signs in to, or null when its server record is gone.</summary>
    public static ServerRecord? ServerOf(ServerConfig config, ProfileRecord? profile) =>
        profile is null ? null : config.Servers.FirstOrDefault(s => s.Id == profile.ServerId);

    /// <summary>The remembered last profile, falling back to the first — the logon window's initial selection.</summary>
    public static ProfileRecord? LastSelectedProfile(ServerConfig config) =>
        config.Profiles.FirstOrDefault(p => p.Id == config.LastProfile) ?? config.Profiles.FirstOrDefault();

    /// <summary>The profiles that sign in to <paramref name="serverId"/> — what blocks deleting a server in use.</summary>
    public static IReadOnlyList<ProfileRecord> ProfilesOf(ServerConfig config, Guid serverId) =>
        [.. config.Profiles.Where(p => p.ServerId == serverId)];

    /// <summary>A deep copy of a Server record (the archive signing keys list included) — the dialogs edit copies
    /// and write them back, so a field a copy forgets would be erased from every record not edited.</summary>
    public static ServerRecord CopyOf(ServerRecord server) => new()
    {
        Id = server.Id,
        Name = server.Name,
        ApiRootUrl = server.ApiRootUrl,
        Theme = server.Theme,
        Environment = server.Environment,
        ArchiveSigningKeysPem = [.. server.ArchiveSigningKeysPem],
    };

    /// <summary>Removes a profile by id (the last one cannot be removed — there must always be a profile to sign
    /// in with). When the last-used profile is the one removed, the first remaining becomes the remembered one.</summary>
    public static bool TryDeleteProfile(Guid profileId)
    {
        var config = Load();
        if (config.Profiles.Count <= 1 || config.Profiles.RemoveAll(p => p.Id == profileId) == 0)
        {
            return false;
        }

        if (config.LastProfile == profileId)
        {
            config.LastProfile = config.Profiles[0].Id;
        }

        Save(config);
        return true;
    }

    /// <summary>The API-root URL of the profile last used (falling back to the first), or null when none exists.</summary>
    public static string? LastServerUrl()
    {
        var config = Load();
        return ServerOf(config, LastSelectedProfile(config))?.ApiRootUrl;
    }

    public static ServerConfig Load()
    {
        try
        {
            if (!File.Exists(Path_))
            {
                return new ServerConfig();
            }

            var json = File.ReadAllText(Path_);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new ServerConfig();
            }

            if (!IsLegacy(json))
            {
                return Normalize(JsonSerializer.Deserialize<ServerConfig>(json) ?? new ServerConfig());
            }

            // Silent migration of the pre-profile servers.json (owner interview 2026-12-14/15): persisted once,
            // in the new shape, so the ids the window picks stay stable across runs.
            var migrated = Migrate(JsonSerializer.Deserialize<LegacyServerConfig>(json) ?? new LegacyServerConfig());
            Save(migrated);
            return migrated;
        }
        catch
        {
            return new ServerConfig();
        }
    }

    public static void Save(ServerConfig config)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path_)!);
            File.WriteAllText(Path_, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Server-config persistence is best-effort; ignore IO errors.
        }
    }

    // A hand-edited file may carry explicit nulls; the rest of the code assumes the lists exist.
    private static ServerConfig Normalize(ServerConfig config)
    {
        config.Servers ??= [];
        config.Profiles ??= [];
        foreach (var server in config.Servers)
        {
            server.ArchiveSigningKeysPem ??= [];
        }

        return config;
    }

    // A pre-profile file has a Servers array and no Profiles array (the new shape always writes Profiles, even
    // when empty). Matched case-insensitively so a hand-edited file is not mistaken for the new shape.
    private static bool IsLegacy(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        return names.Contains("Servers", System.StringComparer.OrdinalIgnoreCase)
            && !names.Contains("Profiles", System.StringComparer.OrdinalIgnoreCase);
    }

    private static ServerConfig Migrate(LegacyServerConfig legacy)
    {
        var config = new ServerConfig { LastLanguage = legacy.LastLanguage };
        foreach (var old in legacy.Servers ?? [])
        {
            var server = new ServerRecord
            {
                Id = Guid.NewGuid(),
                Name = old.Name,
                ApiRootUrl = old.ApiRootUrl,
                Theme = old.Theme,
                Environment = old.Environment,
                ArchiveSigningKeysPem = old.ArchiveSigningKeysPem ?? [],
            };
            config.Servers.Add(server);
            config.Profiles.Add(new ProfileRecord
            {
                Id = Guid.NewGuid(),
                Name = old.Name,
                Username = old.Username,
                ServerId = server.Id,
            });
        }

        // The remembered server becomes the remembered profile; the legacy global LastUsername seeds that
        // profile once when it carries no account yet (the old logon window's compatibility rule).
        if (config.Profiles.FirstOrDefault(p => string.Equals(p.Name, legacy.LastServer, System.StringComparison.OrdinalIgnoreCase)) is { } last)
        {
            config.LastProfile = last.Id;
            if (string.IsNullOrEmpty(last.Username) && legacy.LastUsername is { Length: > 0 } legacyUsername)
            {
                last.Username = legacyUsername;
            }
        }

        return config;
    }

    // The pre-profile file shape, read only to migrate it.
    private sealed class LegacyServerConfig
    {
        public List<LegacyServerProfile> Servers { get; set; } = [];
        public string? LastServer { get; set; }
        public string? LastUsername { get; set; }
        public string? LastLanguage { get; set; }
    }

    private sealed class LegacyServerProfile
    {
        public string Name { get; set; } = string.Empty;
        public string? Username { get; set; }
        public string ApiRootUrl { get; set; } = string.Empty;
        public string? Theme { get; set; }
        public string Environment { get; set; } = string.Empty;
        public List<string>? ArchiveSigningKeysPem { get; set; }
    }
}

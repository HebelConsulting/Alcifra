using System.Reflection;

namespace Alcifra.Presentation;

/// <summary>
/// How a client's build version stands against the server's (issue #2556, owner 2026-12-02): the two are shown side
/// by side wherever a client says which build it is, and the pair is highlighted when they are not the same build.
/// </summary>
/// <remarks>
/// The classification lives here so the web, the desktop, the phone and both command-line tools answer identically —
/// arithmetic, not formatting: which standing a pair has is this class's; the words and colours are each surface's.
/// The rule is the owner's: <b>any difference is a mismatch</b>, worded older/newer where the order can be told. A
/// development build (an unstamped <c>0.0.0-dev</c>) compares like any version and is flagged honestly rather than
/// excused.
///
/// The server already advertises the number (<c>serverVersion</c> on the API root, ADR 0512); this class never reads
/// it — a caller that has both strings asks here what they mean.
/// </remarks>
public static class VersionPair
{
    public enum Standing
    {
        /// <summary>One side did not say (an older server, an unreachable one): nothing to compare.</summary>
        Unknown,

        /// <summary>The same build.</summary>
        Match,

        /// <summary>Both are released versions and the client's is the older one.</summary>
        ClientOlder,

        /// <summary>Both are released versions and the client's is the newer one.</summary>
        ClientNewer,

        /// <summary>They differ, and which is newer cannot be told (a development build, an unusual version string).</summary>
        Mismatch,
    }

    /// <summary>The standing of <paramref name="client"/> against <paramref name="server"/>, either of which may be null.</summary>
    public static Standing Compare(string? client, string? server)
    {
        var mine = Clean(client);
        var theirs = Clean(server);
        if (mine is null || theirs is null)
        {
            return Standing.Unknown;
        }

        if (string.Equals(mine, theirs, StringComparison.Ordinal))
        {
            return Standing.Match;
        }

        // Direction only where both parse as dotted numbers (0.64.1); an unparseable side (0.0.0-dev) still counts as
        // a difference, it just cannot order itself.
        return Version.TryParse(mine, out var mineVersion) && Version.TryParse(theirs, out var theirVersion)
            ? mineVersion < theirVersion ? Standing.ClientOlder : Standing.ClientNewer
            : Standing.Mismatch;
    }

    /// <summary>Whether this standing should be shown as a problem: the client is not the server's build.</summary>
    public static bool Differs(Standing standing) =>
        standing is Standing.ClientOlder or Standing.ClientNewer or Standing.Mismatch;

    /// <summary>
    /// The running build's version, from the assembly's informational version with any build metadata (<c>+sha</c>)
    /// stripped. One implementation for every surface that shows it, so the number the About dialog says and the
    /// number the updater compares can never disagree.
    /// </summary>
    /// <remarks>
    /// A plain local build carries the project's default (<c>0.0.0-dev</c> or <c>1.0.0</c>) and is reported as such —
    /// <see cref="Compare"/> then flags it against a released server, which is the honest answer.
    /// </remarks>
    public static string Running(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0-dev";
        return Clean(informational) ?? "0.0.0-dev";
    }

    private static string? Clean(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var text = version.Trim();
        var plus = text.IndexOf('+');
        return plus >= 0 ? text[..plus] : text;
    }
}

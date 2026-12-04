namespace Alcifra.ConsoleLogging;

/// <summary>
/// The exit codes every command-line tool in this repository speaks (#2592, ADR 1130): <b>one number per DISTINCT
/// failure scenario</b>, so a script can branch on WHY a command failed rather than only that it did.
/// </summary>
/// <remarks>
/// <para>
/// The numbers are public contract: they are named in each tool's README and pinned by <c>ExitCodeTests</c>. Two
/// scenarios never share a number — a shared number is a script that cannot tell a wrong command line from a bug —
/// and a new scenario takes a NEW number here, documented, rather than reusing an existing one.
/// </para>
/// <para>
/// The mapping from a failure to its code lives in the tool's ONE top-level handler (never at scattered return
/// sites), which is what keeps "every failure is non-zero" and "each scenario has its own code" true as commands are
/// added. A tool with a scenario of its own names a constant here, with its sentence, in the same change.
/// </para>
/// <para>
/// <b>An interrupted run is outside the table:</b> it exits <c>128 + N</c> — 130 for SIGINT, 143 for SIGTERM — the
/// POSIX convention every shell and wrapper already understands. Never renumber it into a scenario.
/// </para>
/// </remarks>
public static class ExitCodes
{
    /// <summary>0 — the command did what was asked.</summary>
    public const int Success = 0;

    /// <summary>
    /// 1 — the run completed and its report lists the items that failed: a batch tool's PARTIAL failure (some nodes
    /// exported, one did not), distinct from failing outright.
    /// </summary>
    public const int PartialFailure = 1;

    /// <summary>2 — the command line was wrong: an unknown command, a missing option, a malformed value.</summary>
    public const int Usage = 2;

    /// <summary>
    /// 3 — the installation could not be REACHED: a wrong URL, a stopped server, a firewall, a refused connection.
    /// Distinct from a refusal: nothing answered.
    /// </summary>
    public const int Unreachable = 3;

    /// <summary>
    /// 4 — the operation failed and the tool wrote the reason: a refusal the server answered (with its own sentence),
    /// a validation failure, a domain error such as a refused PIN or an unopenable signature.
    /// </summary>
    public const int Failed = 4;

    /// <summary>5 — an unexpected error: a bug. The tool says "unexpected" and names the exception type.</summary>
    public const int Unexpected = 5;
}

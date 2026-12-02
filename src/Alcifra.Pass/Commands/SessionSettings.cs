using System.ComponentModel;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

/// <summary>
/// Where the installation is, for every command that reads the shared session (ADR 1071): the option names the
/// installation the person MEANS, and a session for another one is refused before a request is made.
/// </summary>
/// <remarks>
/// The option exists because its absence lied: a command run with <c>--url</c> against another host silently ignored
/// the flag, used the machine's saved session, and the resulting 401 told the user to log in to the SAVED
/// installation — the one they had not meant (owner report, 2026-12-02). A named URL that the session does not match
/// now says so, with the login that fixes it.
/// </remarks>
public class SessionSettings : CommandSettings
{
    [CommandOption("--url <URL>")]
    [Description("Base URL of the installation, e.g. https://archive.example.com. Defaults to the shared session's installation.")]
    public string? Url { get; init; }
}

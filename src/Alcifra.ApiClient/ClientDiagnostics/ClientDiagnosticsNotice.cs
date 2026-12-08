namespace Alcifra.ApiClient.ClientDiagnostics;

/// <summary>
/// What a client's diagnostics notice says (#2684 slice B, ADR 1146): the person is TOLD, in plain words, that the
/// server collects this device's logs at or above a level — and may silence it unless the administrator forced the
/// level. Pure arithmetic over the policy and the local switch, so each host's page stays a renderer and the rules are
/// tested without a display.
/// </summary>
public sealed record ClientDiagnosticsNotice(bool Visible, string LevelName, bool SilenceOffered, bool Silenced, bool Forced)
{
    public static readonly ClientDiagnosticsNotice Hidden = new(false, string.Empty, false, false, false);

    public static ClientDiagnosticsNotice Of(ClientDiagnosticsPolicy policy, bool optedOut) =>
        !policy.Enabled
            ? Hidden

            // Forced means the server ignores the local switch (Sending in the reporter): the forced sentence
            // replaces the switch rather than showing a control that would do nothing.
            : policy.Forced
                ? new(true, LevelNameOf(policy.Level), SilenceOffered: false, Silenced: false, Forced: true)
                : new(true, LevelNameOf(policy.Level), SilenceOffered: policy.MaySilence, Silenced: optedOut, Forced: false);

    // The logging level names, which every locale reads as-is.
    private static string LevelNameOf(Presentation.ClientDiagnosticLevel level) => level.ToString();
}

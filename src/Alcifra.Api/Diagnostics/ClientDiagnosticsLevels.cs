using Alcifra.Presentation;

namespace Alcifra.Api.Diagnostics;

/// <summary>Parsing and validation for <see cref="ClientDiagnosticLevel"/> at the API boundary (#2684, ADR 1146).</summary>
internal static class ClientDiagnosticsLevels
{
    /// <summary>An installation-config level name; an unknown name is Off — a typo collects nothing rather than guessing.</summary>
    public static int FromName(string? name) =>
        Enum.TryParse<ClientDiagnosticLevel>(name, ignoreCase: true, out var level) && Enum.IsDefined(level)
            ? (int)level
            : (int)ClientDiagnosticLevel.Off;

    /// <summary>A stored int as the enum, clamped into the defined range (an old row cannot invent a level).</summary>
    public static ClientDiagnosticLevel FromStored(int level) =>
        Enum.IsDefined((ClientDiagnosticLevel)level) ? (ClientDiagnosticLevel)level : ClientDiagnosticLevel.Off;

    public static bool IsDefined(int level) => Enum.IsDefined((ClientDiagnosticLevel)level);
}

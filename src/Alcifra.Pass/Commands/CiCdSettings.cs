using System.ComponentModel;
using Spectre.Console.Cli;

namespace Alcifra.Pass.Commands;

/// <summary>The options every CI/CD store command shares: the installation and whether to re-read the store's tree.</summary>
public class CiCdSettings : SessionSettings
{
    [CommandOption("--refresh")]
    [Description("Read the store's tree from the installation instead of the local cache (five minutes by default).")]
    public bool Refresh { get; init; }
}

using System.ComponentModel;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>Shows this device's offline-sync settings (ADR 1230, ADR 1246): auto-sync and the external merge-tool command.</summary>
public sealed class OfflineSettingsShowCommand(ILogger<OfflineSettingsShowCommand> logger) : OfflineSurface.Command<OfflineSettings>(logger)
{
    protected override Task<int> RunAsync(CommandContext context, OfflineSettings settings, CancellationToken cancellationToken)
    {
        var current = OfflineSyncDeviceSettingsFile.Load();
        Logger.LogInformation("Auto-sync: {AutoSync}", current.AutoSyncEnabled ? "on" : "off");
        Logger.LogInformation("Merge tool: {MergeTool}",
            string.IsNullOrWhiteSpace(current.MergeToolCommand) ? "(none)" : current.MergeToolCommand);
        return Task.FromResult(ExitCodes.Success);
    }
}

public sealed class OfflineSettingsSetSettings : OfflineSettings
{
    [CommandOption("--auto-sync <true|false>")]
    [Description("Whether this device offers to sync clean offline changes when the connection returns (on by default; the tenant may still forbid write-back).")]
    public bool? AutoSync { get; init; }

    [CommandOption("--merge-tool <COMMAND>")]
    [Description("The external three-way merge command, with {base}, {local}, {server} and {result} placeholders; 'none' clears it.")]
    public string? MergeTool { get; init; }

    public override ValidationResult Validate() =>
        AutoSync is null && MergeTool is null
            ? ValidationResult.Error("Name --auto-sync <true|false> or --merge-tool <COMMAND|none>.")
            : ValidationResult.Success();
}

/// <summary>Changes this device's offline-sync settings; an option left out keeps its value (ADR 1246).</summary>
public sealed class OfflineSettingsSetCommand(ILogger<OfflineSettingsSetCommand> logger) : OfflineSurface.Command<OfflineSettingsSetSettings>(logger)
{
    protected override Task<int> RunAsync(CommandContext context, OfflineSettingsSetSettings settings, CancellationToken cancellationToken)
    {
        var current = OfflineSyncDeviceSettingsFile.Load();
        var mergeTool = settings.MergeTool is { } given
            ? string.Equals(given.Trim(), "none", StringComparison.OrdinalIgnoreCase) || given.Trim().Length == 0
                ? null
                : given.Trim()
            : current.MergeToolCommand;
        var updated = new OfflineSyncDeviceSettings
        {
            AutoSyncEnabled = settings.AutoSync ?? current.AutoSyncEnabled,
            MergeToolCommand = mergeTool,
        };
        OfflineSyncDeviceSettingsFile.Save(updated);
        Logger.LogInformation("Offline-sync settings saved.");
        Logger.LogInformation("Auto-sync: {AutoSync}", updated.AutoSyncEnabled ? "on" : "off");
        Logger.LogInformation("Merge tool: {MergeTool}",
            string.IsNullOrWhiteSpace(updated.MergeToolCommand) ? "(none)" : updated.MergeToolCommand);
        return Task.FromResult(ExitCodes.Success);
    }
}

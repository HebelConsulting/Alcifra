using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class ModuleShowSettings : TenantSessionSettings
{
    [CommandArgument(0, "<module-id>")]
    [Description("The module to report, as `module list` names it.")]
    public string ModuleId { get; init; } = string.Empty;
}

/// <summary>
/// Reports ONE module, and REFUSES a module this installation does not have (#2592, ADR 1130): the exit status is the
/// answer a script needs, so a gate does not have to read a listing.
/// </summary>
/// <remarks>
/// <para>
/// Data output (ADR 0906): the state word alone on stdout — <c>active</c> or <c>inactive</c> — for
/// <c>state=$(alcifra module show messenger)</c>; the human summary goes through the logger. An absent module is a
/// <see cref="CliException"/> (exit 4, "the operation failed and the reason is written"), whose sentence lists what
/// the installation does have.
/// </para>
/// <para>
/// This is why the kiosk seeds stopped grepping <c>module list</c> output: "is it listed, and active" is now two exit
/// codes and one captured word, with no wording to parse.
/// </para>
/// </remarks>
public sealed class ModuleShowCommand(ILogger<ModuleShowCommand> logger) : AsyncCommand<ModuleShowSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, ModuleShowSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);

        var listing = await ModuleSurface.ListingAsync(api, cancellationToken);
        var row = ModuleSurface.Row(listing, settings.ModuleId);

        var name = row.TryGetProperty("displayName", out var display) ? display.GetString() ?? string.Empty : string.Empty;
        var active = row.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
        var configurable = Hypermedia.LinksOf(row).ContainsKey("settings");

        logger.LogInformation("Module {ModuleId}: {Name}; state {State}; settings {Settings}.",
            settings.ModuleId, name, active ? "active" : "inactive", configurable ? "declared" : "none");

        // Data output (ADR 0906): the state word alone, so a seed can say `[ "$(alcifra module show x)" = active ]`.
        Console.Out.WriteLine(active ? "active" : "inactive");
        return 0;
    }
}

// REHEARSAL PROBE — never part of the product. The CONTRACT step of the drill (ADR 1156/1157): drops what
// DrillExpand added, in a LATER release, while the code that expanded it still serves. Applied by the chart's
// pre-upgrade Job in scripts/ha-dr-drill.sh's third release.
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Alcifra.Infrastructure.Migrations;

[DbContext(typeof(Persistence.AlcifraDbContext))]
[Migration("20261211121000_DrillContract")]
public partial class DrillContract : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "DrillProbe", table: "Documents");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "DrillProbe", table: "Documents", type: "text", nullable: true);
}

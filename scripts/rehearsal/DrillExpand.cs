// REHEARSAL PROBE — never part of the product. scripts/ha-dr-drill.sh copies this into a scratch worktree and
// builds it into the drill image: an EXPAND step (a nullable column the previous code ignores) that the chart's
// pre-upgrade Job applies while the old pods still serve. ADR 1156/1157.
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Alcifra.Infrastructure.Migrations;

[DbContext(typeof(Persistence.AlcifraDbContext))]
[Migration("20261211120000_DrillExpand")]
public partial class DrillExpand : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "DrillProbe", table: "Documents", type: "text", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "DrillProbe", table: "Documents");
}

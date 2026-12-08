using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ClientDiagnostics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ClientDiagnosticsForced",
                table: "Users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "ClientDiagnosticsLevelOverride",
                table: "Users",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ClientDiagnosticsLevel",
                table: "Tenants",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "ClientDiagnosticEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClientTimestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Level = table.Column<int>(type: "integer", nullable: false),
                    Category = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Message = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    Exception = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ClientKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ClientVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    DeviceLabel = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    InstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientDiagnosticEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClientDiagnosticEntries_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClientDiagnosticEntries_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientInstances",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ClientVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    OperatingSystem = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientInstances", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClientInstances_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClientInstances_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClientDiagnosticEntries_TenantId_Level_ReceivedAt",
                table: "ClientDiagnosticEntries",
                columns: new[] { "TenantId", "Level", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientDiagnosticEntries_TenantId_UserId_ReceivedAt",
                table: "ClientDiagnosticEntries",
                columns: new[] { "TenantId", "UserId", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientDiagnosticEntries_UserId",
                table: "ClientDiagnosticEntries",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_ClientInstances_LastSeenAt",
                table: "ClientInstances",
                column: "LastSeenAt");

            migrationBuilder.CreateIndex(
                name: "IX_ClientInstances_TenantId_UserId_InstanceId",
                table: "ClientInstances",
                columns: new[] { "TenantId", "UserId", "InstanceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClientInstances_UserId",
                table: "ClientInstances",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClientDiagnosticEntries");

            migrationBuilder.DropTable(
                name: "ClientInstances");

            migrationBuilder.DropColumn(
                name: "ClientDiagnosticsForced",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "ClientDiagnosticsLevelOverride",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "ClientDiagnosticsLevel",
                table: "Tenants");
        }
    }
}

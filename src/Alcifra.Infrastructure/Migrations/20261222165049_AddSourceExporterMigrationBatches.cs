using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSourceExporterMigrationBatches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncItemResults_TenantId_UserId_IdempotencyKey",
                table: "OfflineSyncItemResults");

            migrationBuilder.AddColumn<bool>(
                name: "MigrationEnabled",
                table: "Tenants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<Guid>(
                name: "UserId",
                table: "OfflineSyncItemResults",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "ResultJson",
                table: "OfflineSyncItemResults",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SignerKind",
                table: "OfflineSyncItemResults",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceExporterId",
                table: "OfflineSyncItemResults",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "UserId",
                table: "OfflineSyncBatches",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<Guid>(
                name: "DeviceId",
                table: "OfflineSyncBatches",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "MigrationTargetFolderId",
                table: "OfflineSyncBatches",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MigrationTargetKind",
                table: "OfflineSyncBatches",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MigrationTargetName",
                table: "OfflineSyncBatches",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SignerKind",
                table: "OfflineSyncBatches",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceExporterId",
                table: "OfflineSyncBatches",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResultJson",
                table: "OfflineSyncBatchEntries",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncItemResults_SourceExporterId",
                table: "OfflineSyncItemResults",
                column: "SourceExporterId");

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncItemResults_TenantId_SourceExporterId",
                table: "OfflineSyncItemResults",
                columns: new[] { "TenantId", "SourceExporterId" });

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncItemResults_TenantId_SourceExporterId_Idempotenc~",
                table: "OfflineSyncItemResults",
                columns: new[] { "TenantId", "SourceExporterId", "IdempotencyKey" },
                unique: true,
                filter: "\"SourceExporterId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncItemResults_TenantId_UserId_IdempotencyKey",
                table: "OfflineSyncItemResults",
                columns: new[] { "TenantId", "UserId", "IdempotencyKey" },
                unique: true,
                filter: "\"UserId\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_OfflineSyncItemResults_SignerShape",
                table: "OfflineSyncItemResults",
                sql: "(\"SignerKind\" = 0 AND \"UserId\" IS NOT NULL AND \"SourceExporterId\" IS NULL) OR (\"SignerKind\" = 1 AND \"UserId\" IS NULL AND \"SourceExporterId\" IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatches_SourceExporterId",
                table: "OfflineSyncBatches",
                column: "SourceExporterId");

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatches_TenantId_SourceExporterId",
                table: "OfflineSyncBatches",
                columns: new[] { "TenantId", "SourceExporterId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_OfflineSyncBatches_SignerShape",
                table: "OfflineSyncBatches",
                sql: "(\"SignerKind\" = 0 AND \"UserId\" IS NOT NULL AND \"SourceExporterId\" IS NULL AND \"DeviceId\" IS NOT NULL AND \"MigrationTargetKind\" IS NULL AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NULL) OR (\"SignerKind\" = 1 AND \"UserId\" IS NULL AND \"SourceExporterId\" IS NOT NULL AND \"DeviceId\" IS NULL AND \"MigrationTargetKind\" IS NOT NULL AND ((\"MigrationTargetKind\" = 0 AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NOT NULL) OR (\"MigrationTargetKind\" = 1 AND \"MigrationTargetFolderId\" IS NOT NULL AND \"MigrationTargetName\" IS NULL)))");

            migrationBuilder.AddForeignKey(
                name: "FK_OfflineSyncBatches_SourceExporters_SourceExporterId",
                table: "OfflineSyncBatches",
                column: "SourceExporterId",
                principalTable: "SourceExporters",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_OfflineSyncItemResults_SourceExporters_SourceExporterId",
                table: "OfflineSyncItemResults",
                column: "SourceExporterId",
                principalTable: "SourceExporters",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_OfflineSyncBatches_SourceExporters_SourceExporterId",
                table: "OfflineSyncBatches");

            migrationBuilder.DropForeignKey(
                name: "FK_OfflineSyncItemResults_SourceExporters_SourceExporterId",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncItemResults_SourceExporterId",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncItemResults_TenantId_SourceExporterId",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncItemResults_TenantId_SourceExporterId_Idempotenc~",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncItemResults_TenantId_UserId_IdempotencyKey",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OfflineSyncItemResults_SignerShape",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncBatches_SourceExporterId",
                table: "OfflineSyncBatches");

            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncBatches_TenantId_SourceExporterId",
                table: "OfflineSyncBatches");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OfflineSyncBatches_SignerShape",
                table: "OfflineSyncBatches");

            migrationBuilder.DropColumn(
                name: "MigrationEnabled",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ResultJson",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropColumn(
                name: "SignerKind",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropColumn(
                name: "SourceExporterId",
                table: "OfflineSyncItemResults");

            migrationBuilder.DropColumn(
                name: "MigrationTargetFolderId",
                table: "OfflineSyncBatches");

            migrationBuilder.DropColumn(
                name: "MigrationTargetKind",
                table: "OfflineSyncBatches");

            migrationBuilder.DropColumn(
                name: "MigrationTargetName",
                table: "OfflineSyncBatches");

            migrationBuilder.DropColumn(
                name: "SignerKind",
                table: "OfflineSyncBatches");

            migrationBuilder.DropColumn(
                name: "SourceExporterId",
                table: "OfflineSyncBatches");

            migrationBuilder.DropColumn(
                name: "ResultJson",
                table: "OfflineSyncBatchEntries");

            migrationBuilder.AlterColumn<Guid>(
                name: "UserId",
                table: "OfflineSyncItemResults",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "UserId",
                table: "OfflineSyncBatches",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "DeviceId",
                table: "OfflineSyncBatches",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncItemResults_TenantId_UserId_IdempotencyKey",
                table: "OfflineSyncItemResults",
                columns: new[] { "TenantId", "UserId", "IdempotencyKey" },
                unique: true);
        }
    }
}

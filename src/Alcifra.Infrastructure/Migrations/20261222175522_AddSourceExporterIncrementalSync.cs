using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSourceExporterIncrementalSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_OfflineSyncBatches_SignerShape",
                table: "OfflineSyncBatches");

            migrationBuilder.AddColumn<Guid>(
                name: "SourceArchiveId",
                table: "OfflineSyncBatches",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceExporterTargetId",
                table: "OfflineSyncBatches",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SourceExporterEntityLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceExporterId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceArchiveId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    SourceEntityId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetEntityId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceExporterEntityLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SourceExporterEntityLinks_SourceExporters_SourceExporterId",
                        column: x => x.SourceExporterId,
                        principalTable: "SourceExporters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceExporterEntityLinks_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SourceExporterTargets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceExporterId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceArchiveId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceRootDocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetRootDocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceExporterTargets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SourceExporterTargets_Documents_TargetRootDocumentId",
                        column: x => x.TargetRootDocumentId,
                        principalTable: "Documents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceExporterTargets_SourceExporters_SourceExporterId",
                        column: x => x.SourceExporterId,
                        principalTable: "SourceExporters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceExporterTargets_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatches_SourceExporterTargetId",
                table: "OfflineSyncBatches",
                column: "SourceExporterTargetId");

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatches_TenantId_SourceExporterTargetId",
                table: "OfflineSyncBatches",
                columns: new[] { "TenantId", "SourceExporterTargetId" });

            // Existing source-exporter migration batches were created before the stable source archive id existed;
            // their documents carry Guid.Empty as the origin namespace, so backfill exactly that value before the
            // stricter SignerShape check validates every row.
            migrationBuilder.Sql(
                "UPDATE \"OfflineSyncBatches\" SET \"SourceArchiveId\" = '00000000-0000-0000-0000-000000000000' " +
                "WHERE \"SignerKind\" = 1 AND \"SourceArchiveId\" IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_OfflineSyncBatches_SignerShape",
                table: "OfflineSyncBatches",
                sql: "(\"SignerKind\" = 0 AND \"UserId\" IS NOT NULL AND \"SourceExporterId\" IS NULL AND \"DeviceId\" IS NOT NULL AND \"MigrationTargetKind\" IS NULL AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NULL AND \"SourceArchiveId\" IS NULL AND \"SourceExporterTargetId\" IS NULL) OR (\"SignerKind\" = 1 AND \"UserId\" IS NULL AND \"SourceExporterId\" IS NOT NULL AND \"DeviceId\" IS NULL AND \"SourceArchiveId\" IS NOT NULL AND ((\"SourceExporterTargetId\" IS NULL AND \"MigrationTargetKind\" IS NOT NULL AND ((\"MigrationTargetKind\" = 0 AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NOT NULL) OR (\"MigrationTargetKind\" = 1 AND \"MigrationTargetFolderId\" IS NOT NULL AND \"MigrationTargetName\" IS NULL))) OR (\"SourceExporterTargetId\" IS NOT NULL AND \"MigrationTargetKind\" IS NULL AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NULL)))");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporterEntityLinks_SourceExporterId",
                table: "SourceExporterEntityLinks",
                column: "SourceExporterId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporterEntityLinks_TenantId_SourceExporterId_Source~1",
                table: "SourceExporterEntityLinks",
                columns: new[] { "TenantId", "SourceExporterId", "SourceArchiveId", "Kind", "TargetEntityId" });

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporterEntityLinks_TenantId_SourceExporterId_SourceA~",
                table: "SourceExporterEntityLinks",
                columns: new[] { "TenantId", "SourceExporterId", "SourceArchiveId", "Kind", "SourceEntityId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporterTargets_SourceExporterId",
                table: "SourceExporterTargets",
                column: "SourceExporterId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporterTargets_TargetRootDocumentId",
                table: "SourceExporterTargets",
                column: "TargetRootDocumentId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporterTargets_TenantId_SourceArchiveId_SourceRootDo~",
                table: "SourceExporterTargets",
                columns: new[] { "TenantId", "SourceArchiveId", "SourceRootDocumentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporterTargets_TenantId_SourceExporterId",
                table: "SourceExporterTargets",
                columns: new[] { "TenantId", "SourceExporterId" });

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporterTargets_TenantId_TargetRootDocumentId",
                table: "SourceExporterTargets",
                columns: new[] { "TenantId", "TargetRootDocumentId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_OfflineSyncBatches_SourceExporterTargets_SourceExporterTarg~",
                table: "OfflineSyncBatches",
                column: "SourceExporterTargetId",
                principalTable: "SourceExporterTargets",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_OfflineSyncBatches_SourceExporterTargets_SourceExporterTarg~",
                table: "OfflineSyncBatches");

            migrationBuilder.DropTable(
                name: "SourceExporterEntityLinks");

            migrationBuilder.DropTable(
                name: "SourceExporterTargets");

            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncBatches_SourceExporterTargetId",
                table: "OfflineSyncBatches");

            migrationBuilder.DropIndex(
                name: "IX_OfflineSyncBatches_TenantId_SourceExporterTargetId",
                table: "OfflineSyncBatches");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OfflineSyncBatches_SignerShape",
                table: "OfflineSyncBatches");

            migrationBuilder.DropColumn(
                name: "SourceArchiveId",
                table: "OfflineSyncBatches");

            migrationBuilder.DropColumn(
                name: "SourceExporterTargetId",
                table: "OfflineSyncBatches");

            migrationBuilder.AddCheckConstraint(
                name: "CK_OfflineSyncBatches_SignerShape",
                table: "OfflineSyncBatches",
                sql: "(\"SignerKind\" = 0 AND \"UserId\" IS NOT NULL AND \"SourceExporterId\" IS NULL AND \"DeviceId\" IS NOT NULL AND \"MigrationTargetKind\" IS NULL AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NULL) OR (\"SignerKind\" = 1 AND \"UserId\" IS NULL AND \"SourceExporterId\" IS NOT NULL AND \"DeviceId\" IS NULL AND \"MigrationTargetKind\" IS NOT NULL AND ((\"MigrationTargetKind\" = 0 AND \"MigrationTargetFolderId\" IS NULL AND \"MigrationTargetName\" IS NOT NULL) OR (\"MigrationTargetKind\" = 1 AND \"MigrationTargetFolderId\" IS NOT NULL AND \"MigrationTargetName\" IS NULL)))");
        }
    }
}

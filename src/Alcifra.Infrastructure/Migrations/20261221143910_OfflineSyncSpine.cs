using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OfflineSyncSpine : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "OfflineWriteBackAllowed",
                table: "Tenants",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "Origin",
                table: "AuditEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SyncBatchId",
                table: "AuditEvents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SyncCertificateThumbprint",
                table: "AuditEvents",
                type: "character(64)",
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SyncDeviceId",
                table: "AuditEvents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SyncDeviceName",
                table: "AuditEvents",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OfflineSyncBatches",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    BatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    JournalId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CertificateThumbprint = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    Algorithm = table.Column<int>(type: "integer", nullable: false),
                    Signature = table.Column<string>(type: "text", nullable: false),
                    Nonce = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FirstSequence = table.Column<long>(type: "bigint", nullable: false),
                    LastSequence = table.Column<long>(type: "bigint", nullable: false),
                    EntriesHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SweepClaimedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfflineSyncBatches", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfflineSyncBatches_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OfflineSyncBatches_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OfflineSyncItemResults",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdempotencyKey = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<int>(type: "integer", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    ServerEntityId = table.Column<Guid>(type: "uuid", nullable: true),
                    Etag = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AppliedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfflineSyncItemResults", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfflineSyncItemResults_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OfflineSyncItemResults_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OfflineSyncBatchBlobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BatchRowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    ContentType = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfflineSyncBatchBlobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfflineSyncBatchBlobs_OfflineSyncBatches_BatchRowId",
                        column: x => x.BatchRowId,
                        principalTable: "OfflineSyncBatches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OfflineSyncBatchBlobs_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OfflineSyncBatchEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BatchRowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    IdempotencyKey = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<int>(type: "integer", nullable: false),
                    TargetDocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    EntryHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    EntryJson = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ResultCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ResultDetail = table.Column<string>(type: "text", nullable: true),
                    ConflictJson = table.Column<string>(type: "text", nullable: true),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    ServerEntityId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResultEtag = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AttemptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AppliedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfflineSyncBatchEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfflineSyncBatchEntries_OfflineSyncBatches_BatchRowId",
                        column: x => x.BatchRowId,
                        principalTable: "OfflineSyncBatches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OfflineSyncBatchEntries_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AuditEvents_TenantId_SyncBatchId",
                table: "AuditEvents",
                columns: new[] { "TenantId", "SyncBatchId" });

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatchBlobs_BatchRowId_Sha256",
                table: "OfflineSyncBatchBlobs",
                columns: new[] { "BatchRowId", "Sha256" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatchBlobs_TenantId",
                table: "OfflineSyncBatchBlobs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatchEntries_BatchRowId_IdempotencyKey",
                table: "OfflineSyncBatchEntries",
                columns: new[] { "BatchRowId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatchEntries_BatchRowId_Sequence",
                table: "OfflineSyncBatchEntries",
                columns: new[] { "BatchRowId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatchEntries_TenantId_TargetDocumentId",
                table: "OfflineSyncBatchEntries",
                columns: new[] { "TenantId", "TargetDocumentId" });

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatches_TenantId_BatchId",
                table: "OfflineSyncBatches",
                columns: new[] { "TenantId", "BatchId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatches_TenantId_ExpiresAt",
                table: "OfflineSyncBatches",
                columns: new[] { "TenantId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatches_TenantId_UserId",
                table: "OfflineSyncBatches",
                columns: new[] { "TenantId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncBatches_UserId",
                table: "OfflineSyncBatches",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncItemResults_TenantId_UserId",
                table: "OfflineSyncItemResults",
                columns: new[] { "TenantId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncItemResults_TenantId_UserId_IdempotencyKey",
                table: "OfflineSyncItemResults",
                columns: new[] { "TenantId", "UserId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflineSyncItemResults_UserId",
                table: "OfflineSyncItemResults",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OfflineSyncBatchBlobs");

            migrationBuilder.DropTable(
                name: "OfflineSyncBatchEntries");

            migrationBuilder.DropTable(
                name: "OfflineSyncItemResults");

            migrationBuilder.DropTable(
                name: "OfflineSyncBatches");

            migrationBuilder.DropIndex(
                name: "IX_AuditEvents_TenantId_SyncBatchId",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "OfflineWriteBackAllowed",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "Origin",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "SyncBatchId",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "SyncCertificateThumbprint",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "SyncDeviceId",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "SyncDeviceName",
                table: "AuditEvents");
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OfflinePendingSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OfflinePendingBatches",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    BatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    JournalId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    EntriesHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SweepClaimedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfflinePendingBatches", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfflinePendingBatches_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OfflinePendingBatches_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OfflinePendingBlobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PendingBatchRowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    ContentType = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Sealed = table.Column<bool>(type: "boolean", nullable: false),
                    UploadedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfflinePendingBlobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfflinePendingBlobs_OfflinePendingBatches_PendingBatchRowId",
                        column: x => x.PendingBatchRowId,
                        principalTable: "OfflinePendingBatches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OfflinePendingBlobs_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OfflinePendingEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PendingBatchRowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    IdempotencyKey = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<int>(type: "integer", nullable: false),
                    TargetDocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    EntryHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    EntryJson = table.Column<string>(type: "text", nullable: false),
                    IsUnresolved = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfflinePendingEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfflinePendingEntries_OfflinePendingBatches_PendingBatchRow~",
                        column: x => x.PendingBatchRowId,
                        principalTable: "OfflinePendingBatches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OfflinePendingEntries_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingBatches_TenantId_BatchId",
                table: "OfflinePendingBatches",
                columns: new[] { "TenantId", "BatchId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingBatches_TenantId_ExpiresAt",
                table: "OfflinePendingBatches",
                columns: new[] { "TenantId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingBatches_TenantId_UserId_ExpiresAt",
                table: "OfflinePendingBatches",
                columns: new[] { "TenantId", "UserId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingBatches_UserId",
                table: "OfflinePendingBatches",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingBlobs_PendingBatchRowId_Sha256",
                table: "OfflinePendingBlobs",
                columns: new[] { "PendingBatchRowId", "Sha256" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingBlobs_TenantId",
                table: "OfflinePendingBlobs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingEntries_PendingBatchRowId_IdempotencyKey",
                table: "OfflinePendingEntries",
                columns: new[] { "PendingBatchRowId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingEntries_PendingBatchRowId_Sequence",
                table: "OfflinePendingEntries",
                columns: new[] { "PendingBatchRowId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfflinePendingEntries_TenantId_TargetDocumentId",
                table: "OfflinePendingEntries",
                columns: new[] { "TenantId", "TargetDocumentId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OfflinePendingBlobs");

            migrationBuilder.DropTable(
                name: "OfflinePendingEntries");

            migrationBuilder.DropTable(
                name: "OfflinePendingBatches");
        }
    }
}

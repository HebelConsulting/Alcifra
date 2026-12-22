using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSourceExporters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SourceExporters",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServiceAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    SourceSystem = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CertificatePem = table.Column<string>(type: "text", nullable: false),
                    CertificateThumbprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CertificateSerial = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    NotBefore = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    NotAfter = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByServiceAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    RevokedByServiceAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    RevocationReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceExporters", x => x.Id);
                    table.CheckConstraint("CK_SourceExporters_ExactlyOneCreator", "(CASE WHEN \"CreatedByUserId\" IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN \"CreatedByServiceAccountId\" IS NOT NULL THEN 1 ELSE 0 END) = 1");
                    table.CheckConstraint("CK_SourceExporters_RevocationShape", "(\"RevokedAt\" IS NULL AND \"RevokedByUserId\" IS NULL AND \"RevokedByServiceAccountId\" IS NULL AND \"RevocationReason\" IS NULL) OR (\"RevokedAt\" IS NOT NULL AND (CASE WHEN \"RevokedByUserId\" IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN \"RevokedByServiceAccountId\" IS NOT NULL THEN 1 ELSE 0 END) = 1)");
                    table.ForeignKey(
                        name: "FK_SourceExporters_ServiceAccounts_CreatedByServiceAccountId",
                        column: x => x.CreatedByServiceAccountId,
                        principalTable: "ServiceAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceExporters_ServiceAccounts_RevokedByServiceAccountId",
                        column: x => x.RevokedByServiceAccountId,
                        principalTable: "ServiceAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceExporters_ServiceAccounts_ServiceAccountId",
                        column: x => x.ServiceAccountId,
                        principalTable: "ServiceAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceExporters_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceExporters_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceExporters_Users_RevokedByUserId",
                        column: x => x.RevokedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporters_CreatedByServiceAccountId",
                table: "SourceExporters",
                column: "CreatedByServiceAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporters_CreatedByUserId",
                table: "SourceExporters",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporters_RevokedByServiceAccountId",
                table: "SourceExporters",
                column: "RevokedByServiceAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporters_RevokedByUserId",
                table: "SourceExporters",
                column: "RevokedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporters_ServiceAccountId",
                table: "SourceExporters",
                column: "ServiceAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporters_TenantId_CertificateThumbprint",
                table: "SourceExporters",
                columns: new[] { "TenantId", "CertificateThumbprint" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporters_TenantId_ServiceAccountId",
                table: "SourceExporters",
                columns: new[] { "TenantId", "ServiceAccountId" });

            migrationBuilder.CreateIndex(
                name: "IX_SourceExporters_TenantId_SourceSystem",
                table: "SourceExporters",
                columns: new[] { "TenantId", "SourceSystem" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SourceExporters");
        }
    }
}

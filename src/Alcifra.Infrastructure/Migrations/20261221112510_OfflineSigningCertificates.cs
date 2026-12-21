using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OfflineSigningCertificates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "CertificateOfflineSigningSelfServiceEnabled",
                table: "Tenants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "DeviceId",
                table: "EnrolledCertificates",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeviceName",
                table: "EnrolledCertificates",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Purpose",
                table: "EnrolledCertificates",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_EnrolledCertificates_TenantId_UserId_DeviceId",
                table: "EnrolledCertificates",
                columns: new[] { "TenantId", "UserId", "DeviceId" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL AND \"Purpose\" = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EnrolledCertificates_TenantId_UserId_DeviceId",
                table: "EnrolledCertificates");

            migrationBuilder.DropColumn(
                name: "CertificateOfflineSigningSelfServiceEnabled",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "DeviceId",
                table: "EnrolledCertificates");

            migrationBuilder.DropColumn(
                name: "DeviceName",
                table: "EnrolledCertificates");

            migrationBuilder.DropColumn(
                name: "Purpose",
                table: "EnrolledCertificates");
        }
    }
}

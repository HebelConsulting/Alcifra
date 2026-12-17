using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCertificateAttestationPresence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AuthTimeoutSeconds",
                table: "CertificateAttestations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UserAuthType",
                table: "CertificateAttestations",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AuthTimeoutSeconds",
                table: "CertificateAttestations");

            migrationBuilder.DropColumn(
                name: "UserAuthType",
                table: "CertificateAttestations");
        }
    }
}

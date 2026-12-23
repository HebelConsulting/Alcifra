using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Alcifra.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatMessageEditHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ConcurrencyToken",
                table: "ChatMessages",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EditedAt",
                table: "ChatMessages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ChatMessageRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChatMessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionNumber = table.Column<int>(type: "integer", nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatMessageRevisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChatMessageRevisions_ChatMessages_ChatMessageId",
                        column: x => x.ChatMessageId,
                        principalTable: "ChatMessages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChatMessageRevisions_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessageRevisions_ChatMessageId_RevisionNumber",
                table: "ChatMessageRevisions",
                columns: new[] { "ChatMessageId", "RevisionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessageRevisions_TenantId_ChatMessageId_RevisionNumber",
                table: "ChatMessageRevisions",
                columns: new[] { "TenantId", "ChatMessageId", "RevisionNumber" });

            // A DISTINCT token per existing message, like ConcurrencyTokensForTopMutableEntities: the column default
            // is the all-zeros guid, which would match every untouched row as an If-Match.
            migrationBuilder.Sql("""UPDATE "ChatMessages" SET "ConcurrencyToken" = gen_random_uuid();""");

            // Every existing UserPost gets its posted text as revision 1, so its history starts with the original.
            // System entries (Kind > 0) are never editable and carry no revision.
            migrationBuilder.Sql(
                """
                INSERT INTO "ChatMessageRevisions" ("Id", "TenantId", "ChatMessageId", "RevisionNumber", "Body", "CreatedAt")
                SELECT gen_random_uuid(), "TenantId", "Id", 1, "Body", "CreatedAt"
                FROM "ChatMessages" WHERE "Kind" = 0;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChatMessageRevisions");

            migrationBuilder.DropColumn(
                name: "ConcurrencyToken",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "EditedAt",
                table: "ChatMessages");
        }
    }
}

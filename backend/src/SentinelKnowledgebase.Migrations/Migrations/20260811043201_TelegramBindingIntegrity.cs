using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SentinelKnowledgebase.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class TelegramBindingIntegrity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TelegramChatLinks_OwnerUserId_UnlinkedAt",
                table: "TelegramChatLinks");

            migrationBuilder.DropIndex(
                name: "IX_TelegramChatLinks_TelegramChatId_UnlinkedAt",
                table: "TelegramChatLinks");

            migrationBuilder.Sql(
                """
                WITH ranked_links AS (
                    SELECT
                        "Id",
                        ROW_NUMBER() OVER (
                            PARTITION BY "OwnerUserId"
                            ORDER BY "LinkedAt" DESC, "Id" DESC) AS owner_rank,
                        ROW_NUMBER() OVER (
                            PARTITION BY "TelegramChatId"
                            ORDER BY "LinkedAt" DESC, "Id" DESC) AS chat_rank
                    FROM "TelegramChatLinks"
                    WHERE "UnlinkedAt" IS NULL
                )
                UPDATE "TelegramChatLinks" AS links
                SET "UnlinkedAt" = CURRENT_TIMESTAMP
                FROM ranked_links
                WHERE links."Id" = ranked_links."Id"
                    AND (ranked_links.owner_rank > 1 OR ranked_links.chat_rank > 1);

                WITH ranked_codes AS (
                    SELECT
                        "Id",
                        ROW_NUMBER() OVER (
                            PARTITION BY "OwnerUserId"
                            ORDER BY "CreatedAt" DESC, "Id" DESC) AS owner_rank
                    FROM "TelegramLinkCodes"
                    WHERE "ConsumedAt" IS NULL
                )
                UPDATE "TelegramLinkCodes" AS codes
                SET "ConsumedAt" = CURRENT_TIMESTAMP
                FROM ranked_codes
                WHERE codes."Id" = ranked_codes."Id"
                    AND ranked_codes.owner_rank > 1;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramLinkCodes_ActiveOwner",
                table: "TelegramLinkCodes",
                column: "OwnerUserId",
                unique: true,
                filter: "\"ConsumedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChatLinks_ActiveChat",
                table: "TelegramChatLinks",
                column: "TelegramChatId",
                unique: true,
                filter: "\"UnlinkedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChatLinks_ActiveOwner",
                table: "TelegramChatLinks",
                column: "OwnerUserId",
                unique: true,
                filter: "\"UnlinkedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TelegramLinkCodes_ActiveOwner",
                table: "TelegramLinkCodes");

            migrationBuilder.DropIndex(
                name: "IX_TelegramChatLinks_ActiveChat",
                table: "TelegramChatLinks");

            migrationBuilder.DropIndex(
                name: "IX_TelegramChatLinks_ActiveOwner",
                table: "TelegramChatLinks");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChatLinks_OwnerUserId_UnlinkedAt",
                table: "TelegramChatLinks",
                columns: new[] { "OwnerUserId", "UnlinkedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChatLinks_TelegramChatId_UnlinkedAt",
                table: "TelegramChatLinks",
                columns: new[] { "TelegramChatId", "UnlinkedAt" });
        }
    }
}

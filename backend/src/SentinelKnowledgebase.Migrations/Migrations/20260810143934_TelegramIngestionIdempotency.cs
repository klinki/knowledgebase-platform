using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SentinelKnowledgebase.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class TelegramIngestionIdempotency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TelegramIngestedMessages",
                columns: table => new
                {
                    TelegramUpdateId = table.Column<long>(type: "bigint", nullable: false),
                    TelegramChatId = table.Column<long>(type: "bigint", nullable: false),
                    TelegramMessageId = table.Column<long>(type: "bigint", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CaptureId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    ProcessingEnqueuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ProcessingJobId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramIngestedMessages", x => x.TelegramUpdateId);
                    table.ForeignKey(
                        name: "FK_TelegramIngestedMessages_AspNetUsers_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TelegramIngestedMessages_RawCaptures_CaptureId",
                        column: x => x.CaptureId,
                        principalTable: "RawCaptures",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TelegramIngestedMessages_CaptureId",
                table: "TelegramIngestedMessages",
                column: "CaptureId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramIngestedMessages_OwnerUserId",
                table: "TelegramIngestedMessages",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramIngestedMessages_ProcessingEnqueuedAt_CreatedAt",
                table: "TelegramIngestedMessages",
                columns: new[] { "ProcessingEnqueuedAt", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TelegramIngestedMessages_TelegramChatId_TelegramMessageId",
                table: "TelegramIngestedMessages",
                columns: new[] { "TelegramChatId", "TelegramMessageId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TelegramIngestedMessages");
        }
    }
}

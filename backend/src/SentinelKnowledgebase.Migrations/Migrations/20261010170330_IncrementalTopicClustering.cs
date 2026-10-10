using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SentinelKnowledgebase.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class IncrementalTopicClustering : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MetadataAppliedHash",
                table: "InsightClusters",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MetadataInputHash",
                table: "InsightClusters",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MetadataJobId",
                table: "InsightClusters",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MetadataJobQueuedAt",
                table: "InsightClusters",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MetadataPending",
                table: "InsightClusters",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "MetadataSummariesJson",
                table: "InsightClusters",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.CreateTable(
                name: "ClusteringInputNodes",
                columns: table => new
                {
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProcessedInsightId = table.Column<Guid>(type: "uuid", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClusteringInputNodes", x => new { x.OwnerUserId, x.ProcessedInsightId });
                    table.ForeignKey(
                        name: "FK_ClusteringInputNodes_AspNetUsers_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ClusteringInputNodes_ProcessedInsights_ProcessedInsightId",
                        column: x => x.ProcessedInsightId,
                        principalTable: "ProcessedInsights",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OwnerClusteringStates",
                columns: table => new
                {
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedRevision = table.Column<long>(type: "bigint", nullable: false),
                    CompletedRevision = table.Column<long>(type: "bigint", nullable: false),
                    ForceFullRebuildRevision = table.Column<long>(type: "bigint", nullable: false),
                    AlgorithmVersion = table.Column<int>(type: "integer", nullable: false),
                    NextUpdateAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastReconciledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PendingJobId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    JobQueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OwnerClusteringStates", x => x.OwnerUserId);
                    table.ForeignKey(
                        name: "FK_OwnerClusteringStates_AspNetUsers_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ClusteringNeighbors",
                columns: table => new
                {
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceInsightId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetInsightId = table.Column<Guid>(type: "uuid", nullable: false),
                    Rank = table.Column<int>(type: "integer", nullable: false),
                    Similarity = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClusteringNeighbors", x => new { x.OwnerUserId, x.SourceInsightId, x.TargetInsightId });
                    table.ForeignKey(
                        name: "FK_ClusteringNeighbors_ClusteringInputNodes_OwnerUserId_Source~",
                        columns: x => new { x.OwnerUserId, x.SourceInsightId },
                        principalTable: "ClusteringInputNodes",
                        principalColumns: new[] { "OwnerUserId", "ProcessedInsightId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ClusteringNeighbors_ClusteringInputNodes_OwnerUserId_Target~",
                        columns: x => new { x.OwnerUserId, x.TargetInsightId },
                        principalTable: "ClusteringInputNodes",
                        principalColumns: new[] { "OwnerUserId", "ProcessedInsightId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InsightClusters_MetadataPending",
                table: "InsightClusters",
                column: "MetadataPending");

            migrationBuilder.CreateIndex(
                name: "IX_ClusteringInputNodes_ProcessedInsightId",
                table: "ClusteringInputNodes",
                column: "ProcessedInsightId");

            migrationBuilder.CreateIndex(
                name: "IX_ClusteringNeighbors_OwnerUserId_SourceInsightId_Rank",
                table: "ClusteringNeighbors",
                columns: new[] { "OwnerUserId", "SourceInsightId", "Rank" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClusteringNeighbors_OwnerUserId_TargetInsightId",
                table: "ClusteringNeighbors",
                columns: new[] { "OwnerUserId", "TargetInsightId" });

            migrationBuilder.CreateIndex(
                name: "IX_OwnerClusteringStates_NextUpdateAt",
                table: "OwnerClusteringStates",
                column: "NextUpdateAt");
            migrationBuilder.Sql("""
                INSERT INTO "OwnerClusteringStates" ("OwnerUserId", "RequestedRevision", "CompletedRevision", "ForceFullRebuildRevision", "AlgorithmVersion", "NextUpdateAt")
                SELECT owners."OwnerUserId", 1, 0, 0, 0, CURRENT_TIMESTAMP + INTERVAL '2 minutes'
                FROM (
                    SELECT DISTINCT "OwnerUserId" FROM "ProcessedInsights" WHERE NOT "IsDeleted"
                    UNION SELECT DISTINCT "OwnerUserId" FROM "InsightClusters"
                ) owners
                ON CONFLICT ("OwnerUserId") DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClusteringNeighbors");

            migrationBuilder.DropTable(
                name: "OwnerClusteringStates");

            migrationBuilder.DropTable(
                name: "ClusteringInputNodes");

            migrationBuilder.DropIndex(
                name: "IX_InsightClusters_MetadataPending",
                table: "InsightClusters");

            migrationBuilder.DropColumn(
                name: "MetadataAppliedHash",
                table: "InsightClusters");

            migrationBuilder.DropColumn(
                name: "MetadataInputHash",
                table: "InsightClusters");

            migrationBuilder.DropColumn(
                name: "MetadataJobId",
                table: "InsightClusters");

            migrationBuilder.DropColumn(
                name: "MetadataJobQueuedAt",
                table: "InsightClusters");

            migrationBuilder.DropColumn(
                name: "MetadataPending",
                table: "InsightClusters");

            migrationBuilder.DropColumn(
                name: "MetadataSummariesJson",
                table: "InsightClusters");
        }
    }
}

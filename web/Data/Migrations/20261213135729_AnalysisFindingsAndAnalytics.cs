using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeworkPlatform.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AnalysisFindingsAndAnalytics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ModelVersion",
                table: "AIAnalyses",
                type: "TEXT",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OverallSummary",
                table: "AIAnalyses",
                type: "TEXT",
                maxLength: 6000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AIAnalysisFindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AIAnalysisId = table.Column<int>(type: "INTEGER", nullable: false),
                    FindingId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    AgentType = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false),
                    Category = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    Severity = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 6000, nullable: false),
                    Evidence = table.Column<string>(type: "TEXT", maxLength: 5000, nullable: false),
                    Suggestion = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AIAnalysisFindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AIAnalysisFindings_AIAnalyses_AIAnalysisId",
                        column: x => x.AIAnalysisId,
                        principalTable: "AIAnalyses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AIAnalyses_SubmissionId_SubmissionVersion_Id",
                table: "AIAnalyses",
                columns: new[] { "SubmissionId", "SubmissionVersion", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_AIAnalysisFindings_AIAnalysisId_FindingId",
                table: "AIAnalysisFindings",
                columns: new[] { "AIAnalysisId", "FindingId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AIAnalysisFindings");

            migrationBuilder.DropIndex(
                name: "IX_AIAnalyses_SubmissionId_SubmissionVersion_Id",
                table: "AIAnalyses");

            migrationBuilder.DropColumn(
                name: "ModelVersion",
                table: "AIAnalyses");

            migrationBuilder.DropColumn(
                name: "OverallSummary",
                table: "AIAnalyses");
        }
    }
}

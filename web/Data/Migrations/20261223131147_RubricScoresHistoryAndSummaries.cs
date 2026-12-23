using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeworkPlatform.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class RubricScoresHistoryAndSummaries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RubricScores",
                table: "Submissions",
                type: "TEXT",
                nullable: false,
                defaultValueSql: "'[]'");

            migrationBuilder.CreateTable(
                name: "StudentSummaries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TeacherId = table.Column<string>(type: "TEXT", nullable: false),
                    StudentId = table.Column<string>(type: "TEXT", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: true),
                    Text = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudentSummaries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StudentSummaries_AspNetUsers_StudentId",
                        column: x => x.StudentId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StudentSummaries_AspNetUsers_TeacherId",
                        column: x => x.TeacherId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StudentSummaries_Courses_CourseId",
                        column: x => x.CourseId,
                        principalTable: "Courses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SubmissionVersions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AssignmentId = table.Column<int>(type: "INTEGER", nullable: false),
                    StudentId = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<string>(type: "TEXT", maxLength: 100000, nullable: false),
                    StoredFileName = table.Column<string>(type: "TEXT", maxLength: 39, nullable: true),
                    OriginalFileName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    FileSize = table.Column<long>(type: "INTEGER", nullable: true),
                    SubmittedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ReviewedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    TeacherGrade = table.Column<int>(type: "INTEGER", nullable: true),
                    TeacherFeedback = table.Column<string>(type: "TEXT", maxLength: 10000, nullable: true),
                    RubricScores = table.Column<string>(type: "TEXT", nullable: false, defaultValueSql: "'[]'")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SubmissionVersions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SubmissionVersions_AspNetUsers_StudentId",
                        column: x => x.StudentId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SubmissionVersions_Assignments_AssignmentId",
                        column: x => x.AssignmentId,
                        principalTable: "Assignments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StudentSummaries_CourseId",
                table: "StudentSummaries",
                column: "CourseId");

            migrationBuilder.CreateIndex(
                name: "IX_StudentSummaries_StudentId",
                table: "StudentSummaries",
                column: "StudentId");

            migrationBuilder.CreateIndex(
                name: "IX_StudentSummaries_TeacherId_StudentId",
                table: "StudentSummaries",
                columns: new[] { "TeacherId", "StudentId" },
                unique: true,
                filter: "\"CourseId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StudentSummaries_TeacherId_StudentId_CourseId",
                table: "StudentSummaries",
                columns: new[] { "TeacherId", "StudentId", "CourseId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SubmissionVersions_AssignmentId_StudentId_ReviewedAt",
                table: "SubmissionVersions",
                columns: new[] { "AssignmentId", "StudentId", "ReviewedAt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SubmissionVersions_StoredFileName",
                table: "SubmissionVersions",
                column: "StoredFileName");

            migrationBuilder.CreateIndex(
                name: "IX_SubmissionVersions_StudentId",
                table: "SubmissionVersions",
                column: "StudentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StudentSummaries");

            migrationBuilder.DropTable(
                name: "SubmissionVersions");

            migrationBuilder.DropColumn(
                name: "RubricScores",
                table: "Submissions");
        }
    }
}

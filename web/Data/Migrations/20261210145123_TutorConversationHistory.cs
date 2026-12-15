using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeworkPlatform.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class TutorConversationHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TutorTurns",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    StudentId = table.Column<string>(type: "TEXT", nullable: false),
                    CourseId = table.Column<int>(type: "INTEGER", nullable: false),
                    AssignmentId = table.Column<int>(type: "INTEGER", nullable: true),
                    Sequence = table.Column<int>(type: "INTEGER", nullable: false),
                    SubmissionId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Question = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    Explanation = table.Column<string>(type: "TEXT", maxLength: 6000, nullable: false),
                    NextStep = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    CitationsJson = table.Column<string>(type: "TEXT", maxLength: 12000, nullable: false, defaultValue: "[]"),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TutorTurns", x => x.Id);
                    table.CheckConstraint("CK_TutorTurns_Sequence", "Sequence >= 1");
                    table.CheckConstraint("CK_TutorTurns_Status", "Status IN ('answered', 'no_source', 'guidance_only')");
                    table.ForeignKey(
                        name: "FK_TutorTurns_AspNetUsers_StudentId",
                        column: x => x.StudentId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TutorTurns_Assignments_AssignmentId",
                        column: x => x.AssignmentId,
                        principalTable: "Assignments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TutorTurns_Courses_CourseId",
                        column: x => x.CourseId,
                        principalTable: "Courses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TutorTurns_AssignmentId",
                table: "TutorTurns",
                column: "AssignmentId");

            migrationBuilder.CreateIndex(
                name: "IX_TutorTurns_AssignmentScope_Sequence",
                table: "TutorTurns",
                columns: new[] { "StudentId", "CourseId", "AssignmentId", "Sequence" },
                unique: true,
                filter: "\"AssignmentId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TutorTurns_AssignmentScope_SubmissionId",
                table: "TutorTurns",
                columns: new[] { "StudentId", "CourseId", "AssignmentId", "SubmissionId" },
                unique: true,
                filter: "\"AssignmentId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TutorTurns_CourseId",
                table: "TutorTurns",
                column: "CourseId");

            migrationBuilder.CreateIndex(
                name: "IX_TutorTurns_CourseScope_Sequence",
                table: "TutorTurns",
                columns: new[] { "StudentId", "CourseId", "Sequence" },
                unique: true,
                filter: "\"AssignmentId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TutorTurns_CourseScope_SubmissionId",
                table: "TutorTurns",
                columns: new[] { "StudentId", "CourseId", "SubmissionId" },
                unique: true,
                filter: "\"AssignmentId\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TutorTurns");
        }
    }
}

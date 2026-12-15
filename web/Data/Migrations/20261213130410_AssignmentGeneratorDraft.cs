using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomeworkPlatform.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AssignmentGeneratorDraft : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AIDraftId",
                table: "Assignments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LearningObjectives",
                table: "Assignments",
                type: "TEXT",
                maxLength: 4000,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "AssignmentRubricCriteria",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AssignmentId = table.Column<int>(type: "INTEGER", nullable: false),
                    Order = table.Column<int>(type: "INTEGER", nullable: false),
                    Criterion = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    Points = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssignmentRubricCriteria", x => x.Id);
                    table.CheckConstraint("CK_Rubric_Points", "Points BETWEEN 1 AND 100");
                    table.ForeignKey(
                        name: "FK_AssignmentRubricCriteria_Assignments_AssignmentId",
                        column: x => x.AssignmentId,
                        principalTable: "Assignments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Assignments_AIDraftId",
                table: "Assignments",
                column: "AIDraftId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AssignmentRubricCriteria_AssignmentId_Order",
                table: "AssignmentRubricCriteria",
                columns: new[] { "AssignmentId", "Order" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AssignmentRubricCriteria");

            migrationBuilder.DropIndex(
                name: "IX_Assignments_AIDraftId",
                table: "Assignments");

            migrationBuilder.DropColumn(
                name: "AIDraftId",
                table: "Assignments");

            migrationBuilder.DropColumn(
                name: "LearningObjectives",
                table: "Assignments");
        }
    }
}

using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HomeworkPlatform.Web.Tests;

public class TutorConversationMigrationTests
{
    [Fact]
    public async Task UpgradeFromSharedCourseMaterialsPreservesExistingRecordsAndCreatesFilteredUniqueIndexes()
    {
        using var fixture = await OwnershipFixture.CreateAsync();
        await fixture.ReadAsync(async db =>
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261201121507_SharedCourseMaterials");

            await db.Database.ExecuteSqlRawAsync(
                "UPDATE Courses SET Description = 'Preserved course description' WHERE Id = {0}",
                fixture.CourseAId);
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE Assignments SET Description = 'Preserved assignment description' WHERE Id = {0}",
                fixture.AssignmentAId);

            await migrator.MigrateAsync();

            var course = await db.Courses.AsNoTracking().SingleAsync(c => c.Id == fixture.CourseAId);
            var assignment = await db.Assignments.AsNoTracking().SingleAsync(a => a.Id == fixture.AssignmentAId);
            var submission = await db.Submissions.AsNoTracking().SingleAsync(s => s.Id == fixture.SubmissionAId);
            Assert.Equal("Preserved course description", course.Description);
            Assert.Equal("Preserved assignment description", assignment.Description);
            Assert.Equal("Alice-private-content", submission.Content);

            var indexNames = await db.Database
                .SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'index' AND tbl_name = 'TutorTurns'")
                .ToListAsync();
            Assert.Contains("IX_TutorTurns_CourseScope_Sequence", indexNames);
            Assert.Contains("IX_TutorTurns_CourseScope_SubmissionId", indexNames);
            Assert.Contains("IX_TutorTurns_AssignmentScope_Sequence", indexNames);
            Assert.Contains("IX_TutorTurns_AssignmentScope_SubmissionId", indexNames);

            // Course scope (AssignmentId IS NULL) and assignment scope (AssignmentId IS NOT NULL) are independent
            db.TutorTurns.Add(new TutorTurn
            {
                StudentId = fixture.StudentAId,
                CourseId = fixture.CourseAId,
                AssignmentId = null,
                Sequence = 1,
                SubmissionId = "sub-1",
                Question = "Course question",
                Explanation = "Course answer",
                NextStep = "Next",
                Status = "answered",
                CitationsJson = "[]"
            });
            db.TutorTurns.Add(new TutorTurn
            {
                StudentId = fixture.StudentAId,
                CourseId = fixture.CourseAId,
                AssignmentId = fixture.AssignmentAId,
                Sequence = 1,
                SubmissionId = "sub-1",
                Question = "Assignment question",
                Explanation = "Assignment answer",
                NextStep = "Next",
                Status = "answered",
                CitationsJson = "[]"
            });
            await db.SaveChangesAsync();

            // Duplicate course-scope sequence (AssignmentId IS NULL) must fail unique filtered index
            var duplicateCourseSeq = new TutorTurn
            {
                StudentId = fixture.StudentAId,
                CourseId = fixture.CourseAId,
                AssignmentId = null,
                Sequence = 1,
                SubmissionId = "sub-2",
                Question = "Dup seq",
                Explanation = "Dup",
                NextStep = "Next",
                Status = "answered",
                CitationsJson = "[]"
            };
            db.TutorTurns.Add(duplicateCourseSeq);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.Entry(duplicateCourseSeq).State = EntityState.Detached;

            // Duplicate course-scope submissionId (AssignmentId IS NULL) must fail unique filtered index
            var duplicateCourseSub = new TutorTurn
            {
                StudentId = fixture.StudentAId,
                CourseId = fixture.CourseAId,
                AssignmentId = null,
                Sequence = 2,
                SubmissionId = "sub-1",
                Question = "Dup sub",
                Explanation = "Dup",
                NextStep = "Next",
                Status = "answered",
                CitationsJson = "[]"
            };
            db.TutorTurns.Add(duplicateCourseSub);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.Entry(duplicateCourseSub).State = EntityState.Detached;

            // Duplicate assignment-scope sequence must fail unique filtered index
            var duplicateAssignmentSeq = new TutorTurn
            {
                StudentId = fixture.StudentAId,
                CourseId = fixture.CourseAId,
                AssignmentId = fixture.AssignmentAId,
                Sequence = 1,
                SubmissionId = "sub-3",
                Question = "Dup assignment seq",
                Explanation = "Dup",
                NextStep = "Next",
                Status = "answered",
                CitationsJson = "[]"
            };
            db.TutorTurns.Add(duplicateAssignmentSeq);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.Entry(duplicateAssignmentSeq).State = EntityState.Detached;

            // Duplicate assignment-scope submissionId must fail unique filtered index
            var duplicateAssignmentSub = new TutorTurn
            {
                StudentId = fixture.StudentAId,
                CourseId = fixture.CourseAId,
                AssignmentId = fixture.AssignmentAId,
                Sequence = 2,
                SubmissionId = "sub-1",
                Question = "Dup assignment sub",
                Explanation = "Dup",
                NextStep = "Next",
                Status = "answered",
                CitationsJson = "[]"
            };
            db.TutorTurns.Add(duplicateAssignmentSub);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            return true;
        });
    }
}

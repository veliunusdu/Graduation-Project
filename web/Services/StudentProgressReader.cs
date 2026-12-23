using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models;
using HomeworkPlatform.Web.Models.Domain;
using Microsoft.EntityFrameworkCore;
namespace HomeworkPlatform.Web.Services;

/// <summary>A student's own progress, based only on grades and rubric points the teacher has given.</summary>
public class StudentProgressReader(ApplicationDbContext database)
{
    /// <summary>Returns null when the student is not enrolled in the requested course.</summary>
    public async Task<StudentProgressViewModel?> ReadAsync(string studentId, int? courseId, CancellationToken ct)
    {
        var enrollments = await database.StudentCourses.AsNoTracking().Include(e => e.Course)
            .Where(e => e.StudentId == studentId && e.Course.IsActive).OrderBy(e => e.Course.Name).ToListAsync(ct);
        if (courseId.HasValue && enrollments.All(e => e.CourseId != courseId)) return null;
        var courses = enrollments.Where(e => courseId == null || e.CourseId == courseId).ToDictionary(e => e.CourseId);
        var courseIds = courses.Keys.ToList();

        var submissions = await database.Submissions.AsNoTracking().Where(s => s.StudentId == studentId).ToDictionaryAsync(s => s.AssignmentId, ct);
        // The same rules as the teacher's analytics: due date order, and work that was already past due on enrollment is not expected.
        var assignments = (await database.Assignments.AsNoTracking().Include(a => a.RubricCriteria)
                .Where(a => courseIds.Contains(a.CourseId)).ToListAsync(ct))
            .Where(a => submissions.ContainsKey(a.Id) || !(a.DueDate?.Date < courses[a.CourseId].EnrolledAt.Date))
            .OrderBy(a => a.DueDate ?? a.CreatedAt).ThenBy(a => a.Id).ToList();

        var rows = assignments.Select(a =>
        {
            var submission = submissions.GetValueOrDefault(a.Id);
            var state = submission?.ReviewedAt != null ? StudentAssignmentState.Graded
                : submission != null ? StudentAssignmentState.AwaitingReview
                : a.DueDate?.Date < DateTime.UtcNow.Date ? StudentAssignmentState.Overdue : StudentAssignmentState.NotSubmitted;
            return new StudentAnalyticsAssignment(a.Id, a.Title, courses[a.CourseId].Course.Name, a.DueDate, submission?.Id,
                submission?.CreatedAt, false, state, submission?.TeacherGrade, null);
        }).ToList();

        var graded = assignments.Where(a => submissions.GetValueOrDefault(a.Id)?.TeacherGrade != null)
            .Select(a => (Assignment: a, Submission: submissions[a.Id])).ToList();
        var criteria = graded.SelectMany(item => item.Submission.RubricScores.Select(score => (item.Assignment, Score: score)))
            .GroupBy(item => (item.Assignment.CourseId, Name: item.Score.Criterion.Trim().ToUpperInvariant()))
            .Select(group => new ProgressTopic(group.First().Score.Criterion.Trim(),
                100.0 * group.Sum(item => item.Score.Points) / group.Sum(item => item.Score.MaxPoints), group.Count(), true,
                courses[group.Key.CourseId].Course,
                string.Join('\n', group.SelectMany(item => item.Assignment.RubricCriteria
                    .Where(row => row.Criterion.Trim().Equals(item.Score.Criterion.Trim(), StringComparison.OrdinalIgnoreCase))
                    .Select(row => row.Description)))));
        var wholeAssignments = graded.Where(item => item.Submission.RubricScores.Count == 0)
            .Select(item => new ProgressTopic(item.Assignment.Title, item.Submission.TeacherGrade!.Value, 1, false,
                courses[item.Assignment.CourseId].Course, item.Assignment.LearningObjectives));
        return new(courseId, enrollments.Select(e => e.Course).ToList(), rows,
            criteria.Concat(wholeAssignments).OrderBy(topic => topic.Percent).ThenBy(topic => topic.Name).ToList());
    }
}

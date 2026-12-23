using System.Net;
using System.Text.Json;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace HomeworkPlatform.Web.Tests;

public class TeacherAnalyticsTests
{
    [Fact]
    public async Task AnalyticsCountsLatestCurrentResultsAndOnlyOwnedCourses()
    {
        using var fixture = await OwnershipFixture.CreateAsync();
        using var teacher = await fixture.TeacherAsync();
        using var student = await fixture.StudentAsync();
        await fixture.ReadAsync(async db =>
        {
            var submissions = await db.Submissions.OrderBy(s => s.Id).ToListAsync();
            var first = submissions.Single(s => s.Id == fixture.SubmissionAId);
            var second = submissions.Single(s => s.Id == fixture.SubmissionBId);
            var changed = new Submission { AssignmentId = fixture.FreshAssignmentId, StudentId = fixture.StudentAId };
            var foreign = new Submission { AssignmentId = fixture.AssignmentBId, StudentId = fixture.StudentAId };
            db.Submissions.AddRange(changed, foreign);
            await db.SaveChangesAsync();

            db.AIAnalyses.AddRange(
                Analysis(first, AnalysisStatus.Completed, "duplication"),
                Analysis(first, AnalysisStatus.Completed, "validation"),
                Analysis(second, AnalysisStatus.Partial, "validation"),
                Analysis(changed, AnalysisStatus.Completed, "readability", changed.UpdatedAt.AddMinutes(-5)),
                Analysis(foreign, AnalysisStatus.Completed, "credentials"));
            return await db.SaveChangesAsync();
        });

        using var report = JsonDocument.Parse(await teacher.GetStringAsync("/Teacher/AnalyticsData"));
        Assert.Equal(3, report.RootElement.GetProperty("submissions").GetInt32());
        Assert.Equal(1, report.RootElement.GetProperty("completed").GetInt32());
        Assert.Equal(1, report.RootElement.GetProperty("partial").GetInt32());
        var issue = Assert.Single(report.RootElement.GetProperty("commonIssues").EnumerateArray());
        Assert.Equal("validation", issue.GetProperty("category").GetString());
        Assert.Equal("low", issue.GetProperty("severity").GetString());
        Assert.Equal(2, issue.GetProperty("count").GetInt32());
        Assert.Equal(2, issue.GetProperty("students").GetInt32());
        Assert.Single(report.RootElement.GetProperty("courses").EnumerateArray());
        var html = await teacher.GetStringAsync($"/Teacher/Analytics?courseId={fixture.CourseAId}");
        Assert.Contains("Common issues", html);
        Assert.Contains("validation", html);
        Assert.DoesNotContain("Beta-private-course", html);
        Assert.Equal(HttpStatusCode.NotFound, (await teacher.GetAsync($"/Teacher/AnalyticsData?courseId={fixture.CourseBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await teacher.GetAsync($"/Teacher/Analytics?courseId={fixture.CourseBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await student.GetAsync("/Teacher/AnalyticsData")).StatusCode);
    }

    [Fact]
    public async Task OverviewSummarizesGradesAndPutsStudentsNeedingAttentionFirst()
    {
        using var fixture = await OwnershipFixture.CreateAsync();
        using var teacher = await fixture.TeacherAsync();
        // Student A: 90, 80, then 70 (exactly 15 below 85). Student B: 60 late, two overdue assignments, one not due yet.
        await SeedGradesAsync(fixture, [90, 80, 70, null], [60, null, null, null]);

        using var report = JsonDocument.Parse(await teacher.GetStringAsync($"/Teacher/AnalyticsData?courseId={fixture.CourseAId}"));
        var root = report.RootElement;
        Assert.Equal(75, root.GetProperty("averageGrade").GetDouble());
        Assert.Equal(8, root.GetProperty("assigned").GetInt32());
        Assert.Equal(4, root.GetProperty("submitted").GetInt32());
        Assert.Equal(50, root.GetProperty("submissionRate").GetDouble());
        Assert.Equal(0, root.GetProperty("awaitingReview").GetInt32());
        Assert.Equal(2, root.GetProperty("needingAttention").GetInt32());
        Assert.Equal([0, 1, 1, 0], root.GetProperty("gradeBands").EnumerateArray().Select(band => band.GetProperty("students").GetInt32()));
        var averages = root.GetProperty("assignments").EnumerateArray().Select(a => a.GetProperty("average")).ToList();
        Assert.Equal(75, averages[0].GetDouble());
        Assert.Equal(JsonValueKind.Null, averages[3].ValueKind);

        var students = root.GetProperty("students").EnumerateArray().ToDictionary(s => s.GetProperty("studentId").GetString()!);
        var dropped = students[fixture.StudentAId];
        Assert.Equal(80, dropped.GetProperty("average").GetDouble());
        Assert.Equal(-15, dropped.GetProperty("trend").GetDouble());
        Assert.Contains("15 points below", Assert.Single(Reasons(dropped)));
        var missing = students[fixture.StudentBId];
        Assert.Equal(60, missing.GetProperty("average").GetDouble());
        Assert.Equal(1, missing.GetProperty("late").GetInt32());
        Assert.Equal(2, missing.GetProperty("overdueMissing").GetInt32());
        Assert.Contains("2 overdue", Assert.Single(Reasons(missing)));
    }

    [Theory]
    [InlineData(50, 50, 36, 0)] // average 45.3 is low, drop is 14
    [InlineData(50, 50, 50, 1)] // exactly 50 is not low
    public async Task AttentionRulesUseTheirExactLimits(int first, int second, int third, int calm)
    {
        using var fixture = await OwnershipFixture.CreateAsync();
        using var teacher = await fixture.TeacherAsync();
        // Student B misses only one overdue assignment.
        await SeedGradesAsync(fixture, [first, second, third, null], [80, 80, null, null]);
        using var report = JsonDocument.Parse(await teacher.GetStringAsync("/Teacher/AnalyticsData"));
        var rows = report.RootElement.GetProperty("students").EnumerateArray().ToList();
        Assert.Equal(1 + calm, rows.Count(row => !row.GetProperty("needsAttention").GetBoolean()));
        if (calm == 0)
        {
            Assert.Equal(fixture.StudentAId, rows[0].GetProperty("studentId").GetString());
            Assert.Contains("below 50", Assert.Single(Reasons(rows[0])));
        }
    }

    [Fact]
    public async Task StudentPageShowsGradesStrengthsAndRecurringIssuesOnlyToTheCourseTeacher()
    {
        using var fixture = await OwnershipFixture.CreateAsync();
        using var teacher = await fixture.TeacherAsync();
        using var other = await fixture.TeacherAsync(other: true);
        using var student = await fixture.StudentAsync();
        await SeedGradesAsync(fixture, [90, 71, null, null], [60, null, null, null]);
        await fixture.ReadAsync(async db =>
        {
            var submissions = await db.Submissions.Where(s => s.StudentId == fixture.StudentAId).OrderBy(s => s.Id).ToListAsync();
            db.AIAnalyses.AddRange(submissions.Select(s => Analysis(s, AnalysisStatus.Completed, "error_handling")));
            return await db.SaveChangesAsync();
        });

        var path = $"/Teacher/StudentAnalytics/{fixture.StudentAId}";
        var html = await teacher.GetStringAsync($"{path}?courseId={fixture.CourseAId}");
        Assert.Contains("student-a@example.test", html);
        Assert.Contains("80.5", html);
        Assert.Contains("student 90, class average 75", html);
        Assert.Contains("issues in 2 of 2", html);
        Assert.Contains("Meeting requirements <small>no issues found", html);
        Assert.Contains("error handling <small>", html);
        Assert.Contains($"/Teacher/Analytics?courseId={fixture.CourseAId}", html);
        Assert.Contains("80.5", await teacher.GetStringAsync(path));
        var overview = await teacher.GetStringAsync($"/Teacher/Analytics?courseId={fixture.CourseAId}");
        Assert.Contains($"{path}?courseId={fixture.CourseAId}", overview);

        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{path}?courseId={fixture.CourseAId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await teacher.GetAsync($"{path}?courseId={fixture.CourseBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await teacher.GetAsync("/Teacher/StudentAnalytics/unknown")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await student.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task WorkDueBeforeEnrollmentCountsOnlyWhenSubmitted()
    {
        using var fixture = await OwnershipFixture.CreateAsync();
        using var teacher = await fixture.TeacherAsync();
        // Student B joins on the third due date: the first (submitted) and third count, the second does not.
        await SeedGradesAsync(fixture, [90, 80, 85, null], [60, null, null, null]);
        await fixture.ReadAsync(async db =>
        {
            var enrollment = await db.StudentCourses.SingleAsync(e => e.StudentId == fixture.StudentBId);
            enrollment.EnrolledAt = DateTime.UtcNow.Date.AddDays(-10).AddHours(15);
            return await db.SaveChangesAsync();
        });

        using var report = JsonDocument.Parse(await teacher.GetStringAsync("/Teacher/AnalyticsData"));
        var row = report.RootElement.GetProperty("students").EnumerateArray()
            .Single(s => s.GetProperty("studentId").GetString() == fixture.StudentBId);
        Assert.Equal(3, row.GetProperty("assigned").GetInt32());
        Assert.Equal(1, row.GetProperty("submitted").GetInt32());
        Assert.Equal(60, row.GetProperty("average").GetDouble());
        Assert.Equal(1, row.GetProperty("overdueMissing").GetInt32());
        Assert.False(row.GetProperty("needsAttention").GetBoolean());
        Assert.Equal([2, 1, 2, 2], report.RootElement.GetProperty("assignments").EnumerateArray().Select(a => a.GetProperty("enrolled").GetInt32()));
        var html = await teacher.GetStringAsync($"/Teacher/StudentAnalytics/{fixture.StudentBId}");
        Assert.Contains("Work 1", html);
        Assert.DoesNotContain("Work 2", html);
        Assert.Contains("Work 3", html);
    }

    // Replaces course A's work with three overdue assignments and one that is due next week.
    // Student B's submissions are all one day late.
    private static Task<int> SeedGradesAsync(OwnershipFixture fixture, int?[] gradesA, int?[] gradesB) => fixture.ReadAsync(async db =>
    {
        db.Submissions.RemoveRange(db.Submissions);
        db.Assignments.RemoveRange(db.Assignments.Where(a => a.CourseId == fixture.CourseAId));
        await db.SaveChangesAsync();
        var today = DateTime.UtcNow.Date;
        foreach (var enrollment in db.StudentCourses) enrollment.EnrolledAt = today.AddDays(-60);
        var work = new[] { -30, -20, -10, 7 }
            .Select((days, i) => new Assignment { CourseId = fixture.CourseAId, Title = $"Work {i + 1}", DueDate = today.AddDays(days) }).ToList();
        db.Assignments.AddRange(work);
        await db.SaveChangesAsync();
        for (var i = 0; i < work.Count; i++)
        {
            Add(work[i], fixture.StudentAId, gradesA[i], 0);
            Add(work[i], fixture.StudentBId, gradesB[i], 1);
        }
        return await db.SaveChangesAsync();

        void Add(Assignment assignment, string studentId, int? grade, int daysLate)
        {
            if (grade == null) return;
            var submitted = assignment.DueDate!.Value.AddDays(daysLate);
            db.Submissions.Add(new() { AssignmentId = assignment.Id, StudentId = studentId, TeacherGrade = grade,
                CreatedAt = submitted, UpdatedAt = submitted, ReviewedAt = submitted.AddDays(1) });
        }
    });

    private static IEnumerable<string> Reasons(JsonElement student) =>
        student.GetProperty("attentionReasons").EnumerateArray().Select(reason => reason.GetString()!);

    private static AIAnalysis Analysis(Submission submission, AnalysisStatus status, string category, DateTime? version = null) =>
        new()
        {
            SubmissionId = submission.Id, SubmissionVersion = version ?? submission.UpdatedAt, Status = status,
            StartedAt = DateTime.UtcNow.AddSeconds(-1), CompletedAt = DateTime.UtcNow,
            Findings = [new()
            {
                FindingId = "finding-1", AgentType = "requirement", Category = category, Severity = "low",
                Status = "needs_review", Title = "Review item", Description = "Needs review.", Suggestion = "Recheck the work."
            }]
        };
}

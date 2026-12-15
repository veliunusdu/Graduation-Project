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
        Assert.Single(report.RootElement.GetProperty("courses").EnumerateArray());
        var html = await teacher.GetStringAsync($"/Teacher/Analytics?courseId={fixture.CourseAId}");
        Assert.Contains("Common issues", html);
        Assert.Contains("validation", html);
        Assert.DoesNotContain("Beta-private-course", html);
        Assert.Equal(HttpStatusCode.NotFound, (await teacher.GetAsync($"/Teacher/AnalyticsData?courseId={fixture.CourseBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await teacher.GetAsync($"/Teacher/Analytics?courseId={fixture.CourseBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await student.GetAsync("/Teacher/AnalyticsData")).StatusCode);
    }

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

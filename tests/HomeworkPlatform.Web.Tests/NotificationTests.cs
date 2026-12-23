using System.Net;
using System.Text.RegularExpressions;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HomeworkPlatform.Web.Tests;

public class NotificationTests
{
    private static async Task<int> UnreadAsync(HttpClient client, string page) =>
        Regex.Match(await client.GetStringAsync(page), "aria-label=\"Notifications, (\\d+) unread\"") is { Success: true } match ? int.Parse(match.Groups[1].Value) : 0;

    // Opens the newest notification that contains the text and returns where it leads.
    private static async Task<string> OpenAsync(HttpClient client, string text)
    {
        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/Notifications"));
        var link = Regex.Matches(html, "(?s)href=\"(/Notifications/Open/\\d+)\">(.*?)</a>").First(match => match.Groups[2].Value.Contains(text)).Groups[1].Value;
        var response = await client.GetAsync(link);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    [Fact]
    public async Task AssignmentSubmissionAndGradeNotifyTheRightPeople()
    {
        using var f = await OwnershipFixture.CreateAsync(); using var teacher = await f.TeacherAsync(); using var other = await f.TeacherAsync(true);
        using var student = await f.StudentAsync(); using var classmate = await f.StudentAsync(true);
        Assert.Equal(0, await UnreadAsync(student, "/Student"));

        await FormClient.PostAsync(teacher, $"/Assignments/Create?courseId={f.CourseAId}", new() { ["Title"] = "Sorting", ["DueDate"] = "2099-01-01" });
        var id = await f.ReadAsync(db => db.Assignments.Where(a => a.Title == "Sorting").Select(a => a.Id).SingleAsync());
        Assert.Equal((1, 1, 0), (await UnreadAsync(student, "/Student"), await UnreadAsync(classmate, "/Student"), await UnreadAsync(teacher, "/Teacher")));
        Assert.Equal($"/StudentWork/Details/{id}", await OpenAsync(student, "New assignment: Sorting"));
        Assert.Equal((0, 1), (await UnreadAsync(student, "/Student"), await UnreadAsync(classmate, "/Student")));

        // Submitting, withdrawing and submitting again leaves one message that opens the current submission.
        Task<int> SubmissionId() => f.ReadAsync(db => db.Submissions.Where(s => s.AssignmentId == id).Select(s => s.Id).SingleAsync());
        await FormClient.PostAsync(student, $"/Submissions/Create?assignmentId={id}", new() { ["Content"] = "One" });
        Assert.Equal(1, await UnreadAsync(teacher, "/Teacher"));
        await FormClient.PostAsync(student, $"/Submissions/Delete/{await SubmissionId()}", new());
        Assert.Equal(0, await UnreadAsync(teacher, "/Teacher"));
        await FormClient.PostAsync(student, $"/Submissions/Create?assignmentId={id}", new() { ["Content"] = "Two" });
        Assert.Equal((1, 0), (await UnreadAsync(teacher, "/Teacher"), await UnreadAsync(other, "/Teacher")));
        var submission = await SubmissionId();
        Assert.Equal($"/Assignments/Submission/{submission}", await OpenAsync(teacher, "Test User submitted Sorting"));

        for (var i = 0; i < 2; i++)
            await FormClient.PostAsync(teacher, $"/Assignments/Review/{submission}", new() { ["Grade"] = "80", ["Feedback"] = "Good" }, $"/Assignments/Submission/{submission}");
        Assert.Equal(1, await UnreadAsync(student, "/Student"));
        Assert.Equal($"/Submissions/Details/{submission}", await OpenAsync(student, "Your work on Sorting was graded"));

        var foreign = await f.ReadAsync(db => db.Notifications.Where(n => n.UserId == f.StudentBId).Select(n => n.Id).FirstAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/Notifications/Open/{foreign}")).StatusCode);
        Assert.Equal(1, await UnreadAsync(classmate, "/Student"));
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(classmate, "/Notifications/MarkAllRead", new(), "/Notifications")).StatusCode);
        Assert.Equal(0, await UnreadAsync(classmate, "/Student"));

        // Leaving the course also removes its messages from view.
        await f.ReadAsync(db => db.StudentCourses.Where(e => e.StudentId == f.StudentBId).ExecuteDeleteAsync());
        Assert.Contains("No notifications yet", await classmate.GetStringAsync("/Notifications"));
        using var anonymous = f.App.NewClient();
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync("/Notifications")).StatusCode);
    }

    [Fact]
    public async Task DueReminderAppearsOnceAndGoesAwayWhenTheWorkIsSubmitted()
    {
        using var f = await OwnershipFixture.CreateAsync(); using var student = await f.StudentAsync();
        async Task SetDueAsync(int days) => await f.ReadAsync(async db =>
        {
            (await db.Assignments.SingleAsync(a => a.Id == f.FreshAssignmentId)).DueDate = DateTime.UtcNow.Date.AddDays(days);
            return await db.SaveChangesAsync();
        });
        await SetDueAsync(3);
        Assert.Equal(0, await UnreadAsync(student, "/Student"));
        await SetDueAsync(1);
        Assert.Equal((1, 1), (await UnreadAsync(student, "/Student"), await UnreadAsync(student, "/Student")));
        Assert.Equal($"/StudentWork/Details/{f.FreshAssignmentId}", await OpenAsync(student, "Fresh assignment is due tomorrow"));
        Assert.Equal(0, await UnreadAsync(student, "/Student"));
        await SetDueAsync(0);
        Assert.Equal(1, await UnreadAsync(student, "/Student"));
        Assert.DoesNotContain("due tomorrow", await student.GetStringAsync("/Notifications"));
        await FormClient.PostAsync(student, $"/Submissions/Create?assignmentId={f.FreshAssignmentId}", new() { ["Content"] = "Done" });
        Assert.Equal(0, await UnreadAsync(student, "/Student"));
        Assert.Contains("No notifications yet", await student.GetStringAsync("/Notifications"));
    }

    [Fact]
    public async Task UpgradeAddsNotificationsAndKeepsData()
    {
        using var f = await OwnershipFixture.CreateAsync();
        await f.ReadAsync(async db =>
        {
            var migrations = db.Database.GetMigrations().ToList();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(migrations[migrations.FindIndex(m => m.EndsWith("_Notifications")) - 1]);
            await migrator.MigrateAsync();
            return 0;
        });
        Assert.Equal((2, 0), (await f.ReadAsync(db => db.Submissions.CountAsync()), await f.ReadAsync(db => db.Notifications.CountAsync())));
    }
}

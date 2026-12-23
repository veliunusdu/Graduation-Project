using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Services.AI;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace HomeworkPlatform.Web.Tests;

public class TeacherGradingToolsTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? Summary { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("/students/summary", request.RequestUri!.AbsolutePath);
            Body = await request.Content!.ReadAsStringAsync(token);
            if (Summary == null) throw new HttpRequestException("offline");
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { summary = Summary }), Encoding.UTF8, "application/json") };
        }
    }

    private static Dictionary<string, string> AssignmentFields(params (string Name, string Points)[] rubric)
    {
        var fields = new Dictionary<string, string> { ["Title"] = "Rubric work", ["Description"] = "Do it", ["DueDate"] = "2030-01-01", ["RubricEdited"] = "true" };
        for (var i = 0; i < rubric.Length; i++)
        {
            // The editor posts free-form keys, because rows can be added and removed.
            fields[$"Rubric[r{i * 2}].Criterion"] = rubric[i].Name;
            fields[$"Rubric[r{i * 2}].Points"] = rubric[i].Points;
        }
        return fields;
    }

    // Dictionary keys are unique, so repeated Rubric.Index values are appended to the form body here.
    private static async Task<HttpResponseMessage> PostRubricAsync(HttpClient client, string path, Dictionary<string, string> fields)
    {
        var html = await client.GetStringAsync(path);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        var pairs = fields.Append(new("__RequestVerificationToken", WebUtility.HtmlDecode(token)))
            .Concat(fields.Keys.Where(key => key.EndsWith("].Criterion")).Select(key => new KeyValuePair<string, string>("Rubric.Index", key[7..^11])));
        return await client.PostAsync(path, new FormUrlEncodedContent(pairs));
    }

    private static async Task<int[]> AddRubricAsync(OwnershipFixture f, int assignmentId, params (string Name, int Points)[] rubric) =>
        await f.ReadAsync(async db =>
        {
            var assignment = await db.Assignments.Include(a => a.RubricCriteria).SingleAsync(a => a.Id == assignmentId);
            assignment.RubricCriteria.AddRange(rubric.Select((row, i) => new AssignmentRubricCriterion { Order = i + 1, Criterion = row.Name, Points = row.Points }));
            await db.SaveChangesAsync();
            return assignment.RubricCriteria.OrderBy(r => r.Order).Select(r => r.Id).ToArray();
        });

    [Fact]
    public async Task TeacherWritesAndEditsRubricByHand()
    {
        using var f = await OwnershipFixture.CreateAsync(); using var teacher = await f.TeacherAsync(); using var student = await f.StudentAsync();
        var create = $"/Assignments/Create?courseId={f.CourseAId}";
        Assert.Equal(HttpStatusCode.OK, (await PostRubricAsync(teacher, create, AssignmentFields(("Design", "50"), ("design ", "50")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostRubricAsync(teacher, create, AssignmentFields(("Design", "101")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostRubricAsync(teacher, create, AssignmentFields(Enumerable.Range(1, 9).Select(i => ($"C{i}", i == 9 ? "20" : "10")).ToArray()))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await PostRubricAsync(teacher, create, AssignmentFields(("Design", "30"), ("Tests", "50"), ("Style", "20")))).StatusCode);

        var assignment = await f.ReadAsync(db => db.Assignments.Include(a => a.RubricCriteria).SingleAsync(a => a.Title == "Rubric work"));
        Assert.Equal(["Design", "Tests", "Style"], assignment.RubricCriteria.OrderBy(r => r.Order).Select(r => r.Criterion));
        Assert.Contains("Tests", await student.GetStringAsync($"/StudentWork/Details/{assignment.Id}"));

        var edit = $"/Assignments/Edit/{assignment.Id}";
        Assert.Contains("value=\"Tests\"", await teacher.GetStringAsync(edit));
        Assert.Equal(HttpStatusCode.Redirect, (await PostRubricAsync(teacher, edit, AssignmentFields(("Design", "40"), ("Testing", "60")))).StatusCode);
        Task<List<string>> Rubric() => f.ReadAsync(db => db.Set<AssignmentRubricCriterion>().Where(r => r.AssignmentId == assignment.Id).OrderBy(r => r.Order).Select(r => r.Criterion + r.Points).ToListAsync());
        Assert.Equal(["Design40", "Testing60"], await Rubric());
        foreach (var (points, message) in new[] { ("58", "It now totals 98: add 2 more."), ("63", "It now totals 103: remove 3.") })
        {
            var html = await (await PostRubricAsync(teacher, edit, AssignmentFields(("Design", "40"), ("Testing", points)))).Content.ReadAsStringAsync();
            Assert.Contains(message, html); Assert.Contains($"value=\"{points}\"", html);
        }
        Assert.Equal(["Design40", "Testing60"], await Rubric());
        // A form without the editor must not wipe the rubric.
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, edit, new() { ["Title"] = "Renamed", ["DueDate"] = "2030-01-01" })).StatusCode);
        Assert.Equal(2, (await Rubric()).Count);
        Assert.Equal(HttpStatusCode.Redirect, (await PostRubricAsync(teacher, edit, AssignmentFields())).StatusCode);
        Assert.Empty(await Rubric());
    }

    [Fact]
    public async Task RubricPointsProduceTheGradeAndSurviveRubricChanges()
    {
        using var f = await OwnershipFixture.CreateAsync(); using var teacher = await f.TeacherAsync();
        var ids = await AddRubricAsync(f, f.AssignmentAId, ("Design", 30), ("Tests", 10));
        var page = $"/Assignments/Submission/{f.SubmissionAId}"; var review = $"/Assignments/Review/{f.SubmissionAId}";
        Assert.Contains("data-rubric-score", await teacher.GetStringAsync(page));

        foreach (var fields in new Dictionary<string, string>[]
        {
            new() { ["Feedback"] = "x", ["Grade"] = "90" },
            new() { ["Feedback"] = "x", [$"Scores[{ids[0]}]"] = "20" },
            new() { ["Feedback"] = "x", [$"Scores[{ids[0]}]"] = "31", [$"Scores[{ids[1]}]"] = "5" },
            new() { ["Feedback"] = "x", [$"Scores[{ids[0]}]"] = "-1", [$"Scores[{ids[1]}]"] = "5" }
        }) Assert.Equal(HttpStatusCode.OK, (await FormClient.PostAsync(teacher, review, fields, page)).StatusCode);
        Assert.Null(await f.ReadAsync(db => db.Submissions.Where(s => s.Id == f.SubmissionAId).Select(s => s.TeacherGrade).SingleAsync()));

        // 25 of 40 is 62.5, which rounds up; a posted grade is ignored.
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, review, new()
            { ["Feedback"] = "Good", ["Grade"] = "1", [$"Scores[{ids[0]}]"] = "22", [$"Scores[{ids[1]}]"] = "3" }, page)).StatusCode);
        Assert.Contains("value=\"22\"", await teacher.GetStringAsync(page));
        await f.ReadAsync(async db => { (await db.Set<AssignmentRubricCriterion>().FindAsync(ids[1]))!.Points = 50; return await db.SaveChangesAsync(); });
        var saved = await f.ReadAsync(db => db.Submissions.AsNoTracking().SingleAsync(s => s.Id == f.SubmissionAId));
        Assert.Equal(63, saved.TeacherGrade);
        Assert.Equal([new RubricScore("Design", 22, 30), new RubricScore("Tests", 3, 10)], saved.RubricScores);

        // The student sees the points that were given, not the rubric as edited afterwards.
        using var owner = await f.StudentAsync();
        var own = await owner.GetStringAsync($"/Submissions/Details/{f.SubmissionAId}");
        Assert.Contains("<span>Design</span><b>22 / 30</b>", own);
        Assert.Contains("<span>Tests</span><b>3 / 10</b>", own);
        using var classmate = await f.StudentAsync(true);
        Assert.DoesNotContain("Points by criterion", await classmate.GetStringAsync($"/Submissions/Details/{f.SubmissionBId}"));

        var student = await teacher.GetStringAsync($"/Teacher/StudentAnalytics/{f.StudentAId}");
        Assert.Contains("Rubric results", student);
        Assert.Matches("(?s)Tests<small>.*<b>30%</b>.*Design<small>.*<b>73.3%</b>", student);
    }

    [Fact]
    public async Task GradedVersionsSurviveEditingAndWithdrawal()
    {
        using var f = await OwnershipFixture.CreateAsync(); using var teacher = await f.TeacherAsync(); using var other = await f.TeacherAsync(true); using var student = await f.StudentAsync();
        var assignmentId = f.AssignmentAId;
        async Task Grade(string grade)
        {
            var id = await f.ReadAsync(db => db.Submissions.Where(s => s.AssignmentId == assignmentId && s.StudentId == f.StudentAId).Select(s => s.Id).SingleAsync());
            Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, $"/Assignments/Review/{id}", new() { ["Grade"] = grade, ["Feedback"] = $"Feedback {grade}" }, $"/Assignments/Submission/{id}")).StatusCode);
        }
        // Changes before grading do not create a version.
        await FormClient.PostAsync(student, $"/Submissions/Edit/{f.SubmissionAId}", new() { ["Content"] = "First text" });
        Assert.Equal(0, await f.ReadAsync(db => db.SubmissionVersions.CountAsync()));
        await Grade("40");
        await FormClient.PostAsync(student, $"/Submissions/Edit/{f.SubmissionAId}", new() { ["Content"] = "Second text" });
        await Grade("55");
        Assert.Contains("keeps the graded version", await student.GetStringAsync($"/Submissions/Delete/{f.SubmissionAId}"));
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(student, $"/Submissions/Delete/{f.SubmissionAId}", new())).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(student, $"/Submissions/Create?assignmentId={assignmentId}", new() { ["Content"] = "Third text" })).StatusCode);
        await Grade("85");
        // The first graded work was on time, so resubmitting it later is not a late submission.
        await f.ReadAsync(async db =>
        {
            (await db.Assignments.SingleAsync(a => a.Id == assignmentId)).DueDate = DateTime.UtcNow.Date.AddDays(-5);
            foreach (var version in db.SubmissionVersions) version.SubmittedAt = version.SubmittedAt.AddDays(-7);
            return await db.SaveChangesAsync();
        });
        using (var report = JsonDocument.Parse(await teacher.GetStringAsync("/Teacher/AnalyticsData")))
            Assert.Equal(0, report.RootElement.GetProperty("students").EnumerateArray()
                .Single(s => s.GetProperty("studentId").GetString() == f.StudentAId).GetProperty("late").GetInt32());

        var current = await f.ReadAsync(db => db.Submissions.SingleAsync(s => s.AssignmentId == assignmentId && s.StudentId == f.StudentAId));
        var html = WebUtility.HtmlDecode(await teacher.GetStringAsync($"/Assignments/Submission/{current.Id}"));
        foreach (var text in new[] { "First text", "Second text", "Feedback 40", "Feedback 55", "▲ 45 points up" }) Assert.Contains(text, html);
        Assert.DoesNotContain("First text", await student.GetStringAsync($"/Submissions/Details/{current.Id}"));
        Assert.Contains("Earlier: 40, 55 (▲ 45)", WebUtility.HtmlDecode(await teacher.GetStringAsync($"/Teacher/StudentAnalytics/{f.StudentAId}")));

        var versionId = await f.ReadAsync(async db =>
        {
            var version = await db.SubmissionVersions.OrderBy(v => v.Id).FirstAsync();
            version.StoredFileName = Guid.NewGuid().ToString("N") + ".upload"; version.OriginalFileName = "old.txt";
            var folder = Path.Combine(f.App.DirectoryPath, "SubmissionFiles");
            Directory.CreateDirectory(folder); await File.WriteAllTextAsync(Path.Combine(folder, version.StoredFileName), "old file");
            await db.SaveChangesAsync();
            return version.Id;
        });
        Assert.Equal("old file", await teacher.GetStringAsync($"/SubmissionFiles/DownloadVersion/{versionId}"));
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/SubmissionFiles/DownloadVersion/{versionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await student.GetAsync($"/SubmissionFiles/DownloadVersion/{versionId}")).StatusCode);

        await FormClient.PostAsync(student, $"/Submissions/Delete/{current.Id}", new());
        await f.ReadAsync(async db => { db.Submissions.RemoveRange(db.Submissions); return await db.SaveChangesAsync(); });
        Assert.Equal(HttpStatusCode.Conflict, (await FormClient.PostAsync(teacher, $"/Assignments/Delete/{assignmentId}", new())).StatusCode);
    }

    [Fact]
    public async Task SummaryIsDraftedAnonymouslyAndStoredOnlyWhenTheTeacherSavesIt()
    {
        var handler = new Handler { Summary = "The student is improving." };
        using var f = await OwnershipFixture.CreateAsync(app => app.ConfigureServices = services =>
            services.AddHttpClient<AIServiceClient>().ConfigurePrimaryHttpMessageHandler(() => handler));
        using var teacher = await f.TeacherAsync(); using var other = await f.TeacherAsync(true); using var student = await f.StudentAsync();
        var page = $"/Teacher/StudentAnalytics/{f.StudentAId}?courseId={f.CourseAId}"; var save = $"/Teacher/SaveStudentSummary/{f.StudentAId}?courseId={f.CourseAId}";

        var draft = await (await FormClient.PostAsync(teacher, page, new() { ["text"] = "" })).Content.ReadAsStringAsync();
        Assert.Contains("The student is improving.", draft); Assert.Contains("not saved yet", draft);
        Assert.DoesNotContain("student-a@example.test", handler.Body); Assert.DoesNotContain("Test User", handler.Body); Assert.DoesNotContain(f.StudentAId, handler.Body);
        Assert.Equal(0, await f.ReadAsync(db => db.StudentSummaries.CountAsync()));

        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, save, new() { ["text"] = "My edited note" }, page)).StatusCode);
        Assert.Contains("My edited note", await teacher.GetStringAsync(page));
        Assert.DoesNotContain("My edited note", await teacher.GetStringAsync($"/Teacher/StudentAnalytics/{f.StudentAId}"));

        handler.Summary = null;
        var failed = await (await FormClient.PostAsync(teacher, page, new() { ["text"] = "Typed but unsaved" })).Content.ReadAsStringAsync();
        Assert.Contains("could not write a summary", failed); Assert.Contains("Typed but unsaved", failed);
        Assert.Equal("My edited note", await f.ReadAsync(db => db.StudentSummaries.Select(s => s.Text).SingleAsync()));

        Assert.Equal(HttpStatusCode.NotFound, (await FormClient.PostAsync(other, save, new() { ["text"] = "x" }, "/Courses/Create")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await student.GetAsync(page)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, save, new() { ["text"] = " " }, page)).StatusCode);
        Assert.Equal(0, await f.ReadAsync(db => db.StudentSummaries.CountAsync()));
    }

    [Fact]
    public async Task ExcelFileHoldsStudentsAndGradesOfOwnedCourses()
    {
        using var f = await OwnershipFixture.CreateAsync(); using var teacher = await f.TeacherAsync(); using var student = await f.StudentAsync();
        await f.ReadAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == f.StudentAId)).FirstName = "=1+1";
            var submission = await db.Submissions.SingleAsync(s => s.Id == f.SubmissionAId);
            submission.TeacherGrade = 77; submission.ReviewedAt = DateTime.UtcNow;
            return await db.SaveChangesAsync();
        });
        using var response = await teacher.GetAsync($"/Teacher/ExportAnalytics?courseId={f.CourseAId}");
        Assert.EndsWith(".xlsx", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        using var workbook = new XLWorkbook(await response.Content.ReadAsStreamAsync());
        var students = workbook.Worksheet("Students"); var grades = workbook.Worksheet("Grades");
        var row = students.RowsUsed().Single(r => r.Cell(2).GetString() == "student-a@example.test").RowNumber();
        Assert.Equal("=1+1 User", students.Cell(row, 1).GetString()); Assert.False(students.Cell(row, 1).HasFormula);
        Assert.Equal(77, students.Cell(row, 3).GetDouble());
        var column = grades.Row(1).CellsUsed().Single(c => c.GetString() == "Alpha-private-assignment").Address.ColumnNumber;
        Assert.Equal(77, grades.Cell(row, column).GetDouble());
        Assert.Equal("Awaiting review", grades.Cell(row == 2 ? 3 : 2, column).GetString());
        Assert.DoesNotContain(grades.Row(1).CellsUsed(), c => c.GetString().Contains("Beta"));
        Assert.Equal(HttpStatusCode.OK, (await teacher.GetAsync("/Teacher/ExportAnalytics")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await teacher.GetAsync($"/Teacher/ExportAnalytics?courseId={f.CourseBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await student.GetAsync("/Teacher/ExportAnalytics")).StatusCode);
    }

    [Fact]
    public async Task UpgradeKeepsExistingGrades()
    {
        using var f = await OwnershipFixture.CreateAsync();
        await f.ReadAsync(async db =>
        {
            var migrations = db.Database.GetMigrations().ToList();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(migrations[migrations.FindIndex(m => m.EndsWith("_RubricScoresHistoryAndSummaries")) - 1]);
            await db.Database.ExecuteSqlAsync($"UPDATE Submissions SET TeacherGrade = 64, TeacherFeedback = 'Kept' WHERE Id = {f.SubmissionAId}");
            await migrator.MigrateAsync();
            return 0;
        });
        var submission = await f.ReadAsync(db => db.Submissions.SingleAsync(s => s.Id == f.SubmissionAId));
        Assert.Equal((64, "Kept", 0), (submission.TeacherGrade, submission.TeacherFeedback, submission.RubricScores.Count));
    }
}

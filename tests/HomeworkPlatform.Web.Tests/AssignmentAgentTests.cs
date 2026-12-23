using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Services.AI;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomeworkPlatform.Web.Tests;

public class AssignmentAgentTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];
        public Func<string, string, Task<HttpResponseMessage>> Reply { get; set; } = (_, _) => Task.FromResult(Json(new { status = "no_source" }));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
            Requests.Add((path, body));
            return await Reply(path, body);
        }
    }

    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json")
    };

    private static Task<OwnershipFixture> Fixture(Handler handler) => OwnershipFixture.CreateAsync(app =>
        app.ConfigureServices = services => services.AddHttpClient<AIServiceClient>().ConfigurePrimaryHttpMessageHandler(() => handler));

    [Fact]
    public async Task TeacherDraftStaysUnpublishedUntilEditedAndPublishedOnce()
    {
        var handler = new Handler();
        using var f = await Fixture(handler);
        using var teacher = await f.TeacherAsync();
        handler.Reply = (path, _) => Task.FromResult(Json(new
        {
            status = "drafted",
            title = "Primary keys",
            description = "Explain how a primary key identifies a row.",
            difficulty = "Intermediate",
            learning_objectives = new[] { "Recognize keys." },
            requirements = new[] { new { title = "Choose a key", description = "Explain your choice.", weight = 100 } },
            rubric = new[] { new { criterion = "Correctness", description = "Unique key.", points = 100 } },
            source_ids = new[] { "c1" }
        }));
        var createUrl = $"/Assignments/Create?courseId={f.CourseAId}";
        var draft = await FormClient.PostAsync(teacher, $"/Assignments/Draft?courseId={f.CourseAId}", new()
        {
            ["Topic"] = " Keys ",
            ["draftDifficulty"] = "Intermediate",
            ["education_level"] = "University",
            ["grade_level"] = "4"
        }, createUrl);
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        var html = await draft.Content.ReadAsStringAsync();
        Assert.Contains("Primary keys", html);
        Assert.Contains("Explain how a primary key identifies a row.", html);
        Assert.Contains("Recognize keys.", html);
        Assert.Contains("Choose a key", html);
        Assert.Contains("Correctness", html);
        Assert.Contains("Publish assignment", html);
        Assert.False(await f.ReadAsync(db => db.Assignments.AnyAsync(a => a.Title == "Primary keys")));
        var draftToken = Regex.Match(html, "name=\"Draft[.]Token\"[^>]*value=\"([^\"]+)\"");
        Assert.True(draftToken.Success);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/assignments/draft", request.Path);
        using var payload = JsonDocument.Parse(request.Body);
        Assert.Equal("Keys", payload.RootElement.GetProperty("topic").GetString());
        var context = payload.RootElement.GetProperty("context");
        Assert.Equal(f.CourseAId, context.GetProperty("course_id").GetInt32());
        Assert.Equal("HighSchool", context.GetProperty("education_level").GetString());
        Assert.Equal(9, context.GetProperty("grade_level").GetInt32());
        Assert.Equal("Intermediate", payload.RootElement.GetProperty("difficulty").GetString());
        Assert.DoesNotContain("qwen", request.Body);
        Assert.DoesNotContain("bge", request.Body);

        var publish = new Dictionary<string, string>
        {
            ["Draft.Token"] = WebUtility.HtmlDecode(draftToken.Groups[1].Value),
            ["Title"] = "Primary keys and examples",
            ["Description"] = "Include a concrete example.",
            ["Draft.Difficulty"] = "Advanced",
            ["Draft.LearningObjectives"] = "Compare candidate keys.",
            ["Draft.Requirements[0].Title"] = "Compare keys",
            ["Draft.Requirements[0].Description"] = "Compare two keys.",
            ["Draft.Requirements[0].Weight"] = "90",
            ["Draft.Rubric[0].Criterion"] = "Comparison",
            ["Draft.Rubric[0].Description"] = "Explain both alternatives.",
            ["Draft.Rubric[0].Points"] = "100",
            ["DueDate"] = "2026-12-01"
        };
        var invalid = new Dictionary<string, string>(publish) { ["Draft.Rubric[0].Points"] = "0" };
        Assert.Equal(HttpStatusCode.OK, (await FormClient.PostAsync(teacher, createUrl, invalid)).StatusCode);
        Assert.False(await f.ReadAsync(db => db.Assignments.AnyAsync(a => a.Title == publish["Title"])));

        var incomplete = new Dictionary<string, string>(publish) { ["Draft.Rubric[0].Points"] = "90" };
        Assert.Contains("add 10 more", await (await FormClient.PostAsync(teacher, createUrl, incomplete)).Content.ReadAsStringAsync());

        var saved = await FormClient.PostAsync(teacher, createUrl, publish);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var repeated = await FormClient.PostAsync(teacher, createUrl, publish);
        Assert.Equal(saved.Headers.Location, repeated.Headers.Location);
        var assignment = await f.ReadAsync(db => db.Assignments.Include(a => a.Requirements)
            .Include(a => a.RubricCriteria).SingleAsync(a => a.Title == publish["Title"]));
        Assert.True(assignment.CreatedByAI);
        Assert.Equal(HomeworkPlatform.Web.Models.Domain.Difficulty.Advanced, assignment.Difficulty);
        Assert.Equal("Compare candidate keys.", assignment.LearningObjectives);
        Assert.Equal(90, Assert.Single(assignment.Requirements).Weight);
        Assert.Equal(100, Assert.Single(assignment.RubricCriteria).Points);
        using var student = await f.StudentAsync();
        var published = await student.GetStringAsync($"/StudentWork/Details/{assignment.Id}");
        Assert.Contains("Compare candidate keys.", published);
        Assert.Contains("Compare two keys.", published);
        Assert.Contains("Explain both alternatives.", published);
    }

    [Fact]
    public async Task AnotherTeacherCannotDraftOrTestTheAssignment()
    {
        var handler = new Handler();
        using var f = await Fixture(handler);
        using var other = await f.TeacherAsync(true);
        Assert.Equal(HttpStatusCode.NotFound, (await FormClient.PostAsync(other, $"/Assignments/Draft?courseId={f.CourseAId}", new() { ["Topic"] = "Keys" }, "/Teacher")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await FormClient.PostAsync(other, $"/Assignments/Check/{f.AssignmentAId}", new(), "/Teacher")).StatusCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SavedAssignmentAndEvidenceUseTheTeachersCourseWithoutTrustingTheBrowser()
    {
        var handler = new Handler();
        using var f = await Fixture(handler);
        using var teacher = await f.TeacherAsync();
        handler.Reply = (_, _) => Task.FromResult(Json(new
        {
            status = "revise",
            summary = "The author list needs a data source.",
            findings = new[] { "Clarify where students should store author names." },
            source_ids = new[] { "4:2" },
            finding_evidence = new[] { new {
                issue = "Clarify where students should store author names.",
                assignment_section = "description",
                assignment_quote = "List books and their authors.",
                course = new { source_id = "4:2", material_id = 4, page_number = 2,
                    quote = "The author list joins books with stored author data." }
            } }
        }));
        await f.ReadAsync(async db =>
        {
            var assignment = await db.Assignments.SingleAsync(a => a.Id == f.AssignmentAId);
            assignment.Description = "Create Books and Loans. List books and their authors.";
            assignment.LearningObjectives = "Practice relational modelling.";
            assignment.Requirements.Add(new AssignmentRequirement { Title = "Model loans", Description = "Link loans to books.", Weight = 80, Order = 1 });
            assignment.RubricCriteria.Add(new AssignmentRubricCriterion { Criterion = "Accuracy", Description = "Verify query results.", Points = 100, Order = 1 });
            assignment.Attachments.Add(new AssignmentAttachment { OriginalFileName = "notes.txt", StoredFileName = "attachment.txt" });
            await db.SaveChangesAsync();
            return true;
        });
        var response = await FormClient.PostAsync(teacher, $"/Assignments/Check/{f.AssignmentAId}", new() { ["course_id"] = f.CourseBId.ToString() }, $"/Assignments/Details/{f.AssignmentAId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("The author list needs a data source.", html);
        Assert.Contains("Clarify where students should store author names.", html);
        Assert.Contains("<q>List books and their authors.</q>", html);
        Assert.Contains("Course material, page 2", html);
        Assert.Contains("<q>The author list joins books with stored author data.</q>", html);
        Assert.Contains("Assignment attachment contents are not checked.", html);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/assignments/review", request.Path);
        using var payload = JsonDocument.Parse(request.Body);
        Assert.Equal(f.CourseAId, payload.RootElement.GetProperty("context").GetProperty("course_id").GetInt32());
        Assert.False(payload.RootElement.TryGetProperty("course_id", out _));
        Assert.Equal("Practice relational modelling.", payload.RootElement.GetProperty("learning_objectives").GetString());
        Assert.Equal("Link loans to books.", payload.RootElement.GetProperty("requirements")[0].GetProperty("description").GetString());
        Assert.Equal(100, payload.RootElement.GetProperty("rubric")[0].GetProperty("points").GetInt32());
        Assert.Equal(1, payload.RootElement.GetProperty("attachment_count").GetInt32());
        Assert.DoesNotContain("attachment.txt", request.Body);
    }

    [Theory]
    [InlineData("ready", "No issue was found in the saved instructions.")]
    [InlineData("no_source", "There is not enough course material for this assignment.")]
    public async Task EmptyFindingListsRenderTheCorrectOutcome(string status, string summary)
    {
        var handler = new Handler
        {
            Reply = (_, _) => Task.FromResult(Json(new { status, summary, findings = Array.Empty<string>() }))
        };
        using var f = await Fixture(handler);
        using var teacher = await f.TeacherAsync();
        await f.ReadAsync(async db =>
        {
            var assignment = await db.Assignments.SingleAsync(a => a.Id == f.AssignmentAId);
            assignment.Description = "";
            assignment.Requirements.Add(new AssignmentRequirement { Title = "Keys",
                Description = "Explain how relational keys identify records.", Weight = 100, Order = 1 });
            await db.SaveChangesAsync();
            return true;
        });
        var response = await FormClient.PostAsync(teacher, $"/Assignments/Check/{f.AssignmentAId}", new(), $"/Assignments/Details/{f.AssignmentAId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains($"<strong>{status}</strong>", html);
        Assert.Contains(summary, html);
        Assert.DoesNotContain("The test agent could not check", html);
    }
}

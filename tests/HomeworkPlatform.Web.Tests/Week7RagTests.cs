using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Services;
using HomeworkPlatform.Web.Services.AI;
using HomeworkPlatform.Web.Services.Files;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
namespace HomeworkPlatform.Web.Tests;

public class Week7RagTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public ConcurrentQueue<(string Path, string Body)> RequestQueue { get; } = new();
        public List<(string Path, string Body)> Requests => RequestQueue.ToList();
        public Func<string, string, CancellationToken, Task<HttpResponseMessage>> Reply { get; set; } = (_, _, _) => Task.FromResult(Json(new { course_id = 0, results = Array.Empty<object>() }));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = await request.Content!.ReadAsStringAsync(token);
            RequestQueue.Enqueue((path, body));
            return await Reply(path, body, token);
        }
    }
    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json") };
    private static object Hit(int course, int material, string id, string text = "Allowed source passage", double score = .9, int page = 2) => new {
        text, score, metadata = new { course_id = course, material_id = material, page_number = page, chunk_id = id }
    };
    private static Task<OwnershipFixture> Fixture(Handler handler, bool shortTimeout = false) => OwnershipFixture.CreateAsync(app => app.ConfigureServices = services => {
        services.AddHttpClient<AIServiceClient>().ConfigurePrimaryHttpMessageHandler(() => handler);
        if (shortTimeout) services.Configure<AIServiceOptions>(o => o.TimeoutSeconds = 1);
    });
    private static async Task<(int Ready, int Foreign, int Failed)> Materials(OwnershipFixture fixture)
    {
        using var scope = fixture.App.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<MaterialFileStore>();
        using var stream = new MemoryStream("Allowed course notes about primary keys and SQL joins."u8.ToArray());
        var file = await store.SaveAsync(new FormFile(stream, 0, stream.Length, "upload", "allowed-notes.txt"));
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var ready = new CourseMaterial { CourseId = fixture.CourseAId, OriginalFileName = file.OriginalName, StoredFileName = file.StoredName, FileSize = file.Size, Status = MaterialStatus.Ready };
        var foreign = new CourseMaterial { CourseId = fixture.CourseBId, OriginalFileName = "foreign-secret.txt", Status = MaterialStatus.Ready };
        var failed = new CourseMaterial { CourseId = fixture.CourseAId, OriginalFileName = "failed-source.txt", Status = MaterialStatus.Failed };
        database.AddRange(ready, foreign, failed); await database.SaveChangesAsync();
        return (ready.Id, foreign.Id, failed.Id);
    }
    private static Task<HttpResponseMessage> Ask(HttpClient client, int course, string question = "Explain primary keys", bool tutor = false, string? tokenPage = null, Dictionary<string, string>? extras = null)
    {
        var fields = extras ?? new(); fields["question"] = question; fields["tutor"] = tutor ? "true" : "false";
        return FormClient.PostAsync(client, $"/StudentCourses/SearchSources/{course}", fields, tokenPage ?? $"/StudentCourses/Details/{course}");
    }
    private static async Task<string> FollowTutorRedirectAsync(HttpClient client, HttpResponseMessage response, int courseId, int? assignmentId = null)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location?.ToString();
        Assert.NotNull(location);
        var expected = assignmentId.HasValue
            ? $"/StudentCourses/Tutor/{courseId}?assignmentId={assignmentId.Value}"
            : $"/StudentCourses/Tutor/{courseId}";
        Assert.Equal(expected, location);
        var page = await client.GetAsync(location);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        return await page.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task CorrectQuestionAndRouteCourseAreSentAsSnakeCaseAndSourcesHaveAuthorizedDownloads()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = (_, _, _) => Task.FromResult(Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "chunk-1") } }));
        var response = await Ask(student, f.CourseAId, "  Explain primary keys  ", extras: new() { ["course_id"] = f.CourseBId.ToString(), ["courseId"] = f.CourseBId.ToString(), ["top_k"] = "999" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var request = Assert.Single(handler.Requests); Assert.Equal("/rag/retrieve", request.Path);
        using var payload = JsonDocument.Parse(request.Body); Assert.Equal("Explain primary keys", payload.RootElement.GetProperty("question").GetString()); Assert.Equal(f.CourseAId, payload.RootElement.GetProperty("course_id").GetInt32()); Assert.Equal(20, payload.RootElement.GetProperty("top_k").GetInt32());
        var html = await response.Content.ReadAsStringAsync(); Assert.Contains("allowed-notes.txt", html); Assert.Contains("Page 2", html); Assert.Contains("Allowed source passage", html); Assert.Contains("Explain primary keys", html); Assert.Contains($"/CourseMaterials/Download/{ids.Ready}", html);
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync($"/CourseMaterials/Download/{ids.Ready}")).StatusCode);
    }

    [Theory]
    [InlineData("foreign-course")]
    [InlineData("inactive-course")]
    [InlineData("unenrolled")]
    public async Task UnauthorizedCourseIsBlockedBeforeAnyAICall(string kind)
    {
        var handler = new Handler(); using var f = await Fixture(handler); await Materials(f); using var student = await f.StudentAsync();
        var id = kind == "foreign-course" ? f.CourseBId : f.CourseAId;
        if (kind == "inactive-course") await f.ReadAsync(db => db.Courses.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsActive, false)));
        if (kind == "unenrolled") await f.ReadAsync(db => db.StudentCourses.Where(e => e.CourseId == id && e.StudentId == f.StudentAId).ExecuteDeleteAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Ask(student, id, tokenPage: "/Student")).StatusCode); Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ForgedForeignFailedLowScoreAndDuplicateSourcesAreNotRendered()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = (_, _, _) => Task.FromResult(Json(new { course_id = f.CourseAId, results = new object[] {
            Hit(f.CourseBId, ids.Foreign, "foreign", "FOREIGN_COURSE_SECRET", .99),
            Hit(f.CourseAId, ids.Foreign, "forged", "FORGED_MATERIAL_SECRET", .98),
            Hit(f.CourseAId, ids.Failed, "failed", "FAILED_MATERIAL_SECRET", .97),
            Hit(f.CourseAId, ids.Ready, "low", "LOW_SCORE_SECRET", .1),
            Hit(f.CourseAId, ids.Ready, "too-high", "INVALID_SCORE_SECRET", 2),
            Hit(f.CourseAId, ids.Ready, "zero-page", "INVALID_PAGE_SECRET", .8, 0),
            Hit(f.CourseAId, ids.Ready, "", "MISSING_CHUNK_SECRET"),
            Hit(f.CourseAId, ids.Ready, "valid", "HIGHEST_VALID_PASSAGE", .96),
            Hit(f.CourseAId, ids.Ready, "valid", "DUPLICATE_SECRET", .95),
            Hit(f.CourseAId, ids.Ready, "valid-2", "SECOND_VALID_PASSAGE", .8),
            Hit(f.CourseAId, ids.Ready, "valid-3", "THIRD_VALID_PASSAGE", .7),
            Hit(f.CourseAId, ids.Ready, "valid-4", "FOURTH_PASSAGE_NOT_SHOWN", .65)
        } }));
        var html = await (await Ask(student, f.CourseAId)).Content.ReadAsStringAsync();
        foreach (var denied in new[] { "FOREIGN_COURSE_SECRET", "FORGED_MATERIAL_SECRET", "FAILED_MATERIAL_SECRET", "LOW_SCORE_SECRET", "INVALID_SCORE_SECRET", "INVALID_PAGE_SECRET", "MISSING_CHUNK_SECRET", "DUPLICATE_SECRET", "FOURTH_PASSAGE_NOT_SHOWN" }) Assert.DoesNotContain(denied, html);
        Assert.Contains("HIGHEST_VALID_PASSAGE", html); Assert.Contains("SECOND_VALID_PASSAGE", html); Assert.Contains("THIRD_VALID_PASSAGE", html);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("oversized")]
    public async Task InvalidQuestionDoesNotReachPython(string question)
    {
        var handler = new Handler(); using var f = await Fixture(handler); await Materials(f); using var student = await f.StudentAsync();
        if (question == "oversized") question = new string('x', 4001);
        Assert.Equal(HttpStatusCode.BadRequest, (await Ask(student, f.CourseAId, question)).StatusCode); Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UnprocessedCourseExplainsMissingMaterialsWithoutCallingAI()
    {
        var handler = new Handler(); using var f = await Fixture(handler); using var student = await f.StudentAsync();
        var response = await Ask(student, f.CourseAId); Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Contains("No ready course materials yet", await response.Content.ReadAsStringAsync()); Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EmptyRetrievalIsAHelpfulResultAndSourceTextIsHtmlEncoded()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = (_, _, _) => Task.FromResult(Json(new { course_id = f.CourseAId, results = Array.Empty<object>() }));
        Assert.Contains("No matching course sources found", await (await Ask(student, f.CourseAId)).Content.ReadAsStringAsync());
        handler.Reply = (_, _, _) => Task.FromResult(Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "safe", "<script>privateMarker()</script>") } }));
        var html = await (await Ask(student, f.CourseAId)).Content.ReadAsStringAsync(); Assert.DoesNotContain("<script>privateMarker()", html); Assert.Contains("&lt;script&gt;", html);
    }

    [Theory]
    [InlineData("http-error")]
    [InlineData("malformed-json")]
    [InlineData("wrong-course")]
    [InlineData("null-results")]
    [InlineData("connection")]
    [InlineData("timeout")]
    public async Task InvalidOrUnavailableAIProducesAControlledError(string kind)
    {
        var handler = new Handler(); using var f = await Fixture(handler, kind == "timeout"); await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = async (_, _, token) => {
            if (kind == "connection") throw new HttpRequestException("private upstream details");
            if (kind == "timeout") await Task.Delay(Timeout.Infinite, token);
            return kind switch {
                "http-error" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("private upstream details") },
                "malformed-json" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("private upstream details") },
                "wrong-course" => Json(new { course_id = f.CourseBId, results = Array.Empty<object>() }),
                _ => Json(new { course_id = f.CourseAId, results = (object?)null })
            };
        };
        var response = await Ask(student, f.CourseAId); Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode); var html = await response.Content.ReadAsStringAsync(); Assert.Contains("student-sidebar", html); Assert.Contains("Course sources could not be searched", html); Assert.DoesNotContain("private upstream details", html);
    }

    [Fact]
    public async Task EnrollmentIsRecheckedAfterRetrieval()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = async (_, _, _) => { await f.ReadAsync(db => db.StudentCourses.Where(e => e.CourseId == f.CourseAId && e.StudentId == f.StudentAId).ExecuteDeleteAsync()); return Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "private") } }); };
        var response = await Ask(student, f.CourseAId); Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); Assert.DoesNotContain("Allowed source passage", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TutorReceivesOnlyValidatedSourcesAndItsAnswerAndCitationsAppearTogether()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        await f.ReadAsync(async db =>
        {
            await db.Courses.Where(c => c.Id == f.CourseAId).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.AllowSharedMaterialSearch, true)
                .SetProperty(c => c.AllowWebSearch, true));
            await db.CourseMaterials.Where(m => m.Id == ids.Foreign)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsShared, true));
            return true;
        });
        handler.Reply = (path, _, _) => Task.FromResult(path.EndsWith("rag/retrieve")
            ? Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "valid", "A primary key identifies one row."), Hit(f.CourseBId, ids.Foreign, "foreign", "FOREIGN_SECRET") } })
            : Json(new { status = "answered", explanation = "A primary key uniquely identifies each record.", next_step = "Identify the key in the Books table.", citations = new[] { "s1" } }));
        var response = await Ask(student, f.CourseAId, tutor: true);
        var html = await FollowTutorRedirectAsync(student, response, f.CourseAId);
        Assert.Contains("A primary key uniquely identifies each record.", html);
        Assert.Contains("allowed-notes.txt", html);
        Assert.Contains("Page 2", html);
        Assert.Contains($"/CourseMaterials/Download/{ids.Ready}", html);
        var storedTurn = await f.ReadAsync(db => db.TutorTurns.AsNoTracking().SingleAsync());
        Assert.DoesNotContain("A primary key identifies one row.", storedTurn.CitationsJson);
        Assert.DoesNotContain("A primary key identifies one row.", storedTurn.Explanation);
        var tutor = handler.Requests.Single(r => r.Path == "/tutor/answer"); Assert.DoesNotContain("FOREIGN_SECRET", tutor.Body); using var payload = JsonDocument.Parse(tutor.Body); Assert.Equal(f.CourseAId, payload.RootElement.GetProperty("context").GetProperty("course_id").GetInt32()); Assert.Equal(1, payload.RootElement.GetProperty("sources").GetArrayLength());
        Assert.DoesNotContain(handler.Requests, request => request.Path == "/rag/retrieve-shared");
        Assert.DoesNotContain(handler.Requests, request => request.Path == "/web/search");
    }

    [Fact]
    public async Task TutorUsesLabelledWebFallbackOnlyWhenTeacherEnabledIt()
    {
        var handler = new Handler(); using var f = await Fixture(handler); await Materials(f); using var student = await f.StudentAsync();
        await f.ReadAsync(db => db.Courses.Where(c => c.Id == f.CourseAId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.AllowWebSearch, true)));
        handler.Reply = (path, _, _) => Task.FromResult(path switch
        {
            "/rag/retrieve" => Json(new { course_id = f.CourseAId, results = Array.Empty<object>() }),
            "/web/search" => Json(new { results = new[] {
                new { source_type = "web", title = "Python loop guide", url = "https://example.edu/python-loops",
                    text = "A for loop processes each list item.", score = .87, retrieved_at = "2026-12-01T10:00:00Z" }
            } }),
            _ => Json(new { status = "answered", explanation = "Use a loop to process each item.", next_step = "Write one small loop.", citations = new[] { "s1" } })
        });

        var response = await Ask(student, f.CourseAId, "How do Python loops work?", tutor: true);
        var html = await FollowTutorRedirectAsync(student, response, f.CourseAId);
        Assert.Contains("WEB SOURCE", html);
        Assert.Contains("Python loop guide", html);
        Assert.Contains("https://example.edu/python-loops", html);
        Assert.Contains("Retrieved 2026-12-01", html);

        Assert.Equal(new[] { "/rag/retrieve", "/web/search", "/tutor/answer" },
            handler.Requests.Select(request => request.Path));
        using var tutor = JsonDocument.Parse(handler.Requests.Single(r => r.Path == "/tutor/answer").Body);
        var source = tutor.RootElement.GetProperty("sources")[0];
        Assert.Equal("web", source.GetProperty("source_type").GetString());
        Assert.Equal("Python loop guide", source.GetProperty("title").GetString());
        Assert.Equal("https://example.edu/python-loops", source.GetProperty("url").GetString());
    }

    [Fact]
    public async Task TutorUsesOnlyExplicitlySharedCompatibleMaterialBeforeWeb()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        var privateId = await f.ReadAsync(async db =>
        {
            await db.Courses.Where(c => c.Id == f.CourseAId).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.AllowSharedMaterialSearch, true)
                .SetProperty(c => c.AllowWebSearch, true));
            await db.CourseMaterials.Where(m => m.Id == ids.Foreign)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsShared, true));
            var privateMaterial = new CourseMaterial
            {
                CourseId = f.CourseBId,
                OriginalFileName = "private-foreign.txt",
                Status = MaterialStatus.Ready
            };
            db.CourseMaterials.Add(privateMaterial);
            await db.SaveChangesAsync();
            return privateMaterial.Id;
        });
        handler.Reply = (path, _, _) => Task.FromResult(path switch
        {
            "/rag/retrieve" => Json(new { course_id = f.CourseAId, results = Array.Empty<object>() }),
            "/rag/retrieve-shared" => Json(new { course_id = f.CourseAId, results = new object[] {
                Hit(f.CourseBId, ids.Foreign, "shared-1", "A shared lesson about database joins."),
                Hit(f.CourseBId, privateId, "private-1", "PRIVATE_FOREIGN_SECRET")
            } }),
            _ => Json(new { status = "answered", explanation = "Use the shared lesson to compare joins.", next_step = "Write one join example.", citations = new[] { "s1" } })
        });

        var response = await Ask(student, f.CourseAId, "How do joins work?", tutor: true);
        var html = await FollowTutorRedirectAsync(student, response, f.CourseAId);
        Assert.Contains("SHARED COURSE SOURCE", html);
        Assert.Contains("foreign-secret.txt", html);
        Assert.Contains("Shared from Beta-private-course", html);
        Assert.DoesNotContain("PRIVATE_FOREIGN_SECRET", html);
        Assert.DoesNotContain($"/CourseMaterials/Download/{ids.Foreign}", html);
        Assert.DoesNotContain(handler.Requests, request => request.Path == "/web/search");

        using var sharedRequest = JsonDocument.Parse(handler.Requests.Single(r => r.Path == "/rag/retrieve-shared").Body);
        Assert.Equal(f.CourseAId, sharedRequest.RootElement.GetProperty("course_id").GetInt32());
        Assert.Equal(new[] { ids.Foreign }, sharedRequest.RootElement.GetProperty("material_ids").EnumerateArray().Select(item => item.GetInt32()));
        using var tutor = JsonDocument.Parse(handler.Requests.Single(r => r.Path == "/tutor/answer").Body);
        Assert.Equal("shared", tutor.RootElement.GetProperty("sources")[0].GetProperty("source_type").GetString());
    }

    [Fact]
    public async Task AssignmentHelpUsesAuthorizedAssignmentContextForRetrievalAndTutor()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        await f.ReadAsync(async db =>
        {
            var assignment = await db.Assignments.SingleAsync(a => a.Id == f.AssignmentAId);
            assignment.Description = "Calculate an average with a loop and handle an empty list.";
            await db.SaveChangesAsync();
            return true;
        });
        handler.Reply = (path, _, _) => Task.FromResult(path.EndsWith("rag/retrieve")
            ? Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "valid", "Use a loop to calculate the average.") } })
            : Json(new { status = "answered", explanation = "Start by planning the loop.", next_step = "Test an empty list.", citations = new[] { "s1" } }));

        var detailsRoute = $"/StudentWork/Details/{f.AssignmentAId}";
        var details = await student.GetStringAsync(detailsRoute);
        Assert.Contains("name=\"assignmentId\"", details);
        Assert.Contains($"value=\"{f.AssignmentAId}\"", details);

        var response = await Ask(student, f.CourseAId, "Bu ödeve yardım et", true, detailsRoute,
            new() { ["assignmentId"] = f.AssignmentAId.ToString() });
        var tutorHtml = await FollowTutorRedirectAsync(student, response, f.CourseAId, f.AssignmentAId);
        Assert.Contains($"name=\"assignmentId\" value=\"{f.AssignmentAId}\"", tutorHtml);
        Assert.Matches(new Regex("<textarea[^>]*name=\"question\"[^>]*></textarea>"), tutorHtml);

        using var retrieval = JsonDocument.Parse(handler.Requests.Single(r => r.Path == "/rag/retrieve").Body);
        var retrievalQuestion = retrieval.RootElement.GetProperty("question").GetString()!;
        Assert.Contains("Bu ödeve yardım et", retrievalQuestion);
        Assert.Contains("Alpha-private-assignment", retrievalQuestion);
        Assert.Contains("Calculate an average with a loop and handle an empty list.", retrievalQuestion);

        using var tutor = JsonDocument.Parse(handler.Requests.Single(r => r.Path == "/tutor/answer").Body);
        Assert.Equal("Bu ödeve yardım et", tutor.RootElement.GetProperty("question").GetString());
        var assignmentContext = tutor.RootElement.GetProperty("assignment");
        Assert.Equal(f.AssignmentAId, assignmentContext.GetProperty("assignment_id").GetInt32());
        Assert.Equal("Alpha-private-assignment", assignmentContext.GetProperty("title").GetString());
        Assert.Contains("Calculate an average", assignmentContext.GetProperty("description").GetString());

        var requestCount = handler.Requests.Count;
        var denied = await Ask(student, f.CourseAId, "Bu ödeve yardım et", true, detailsRoute,
            new() { ["assignmentId"] = f.AssignmentBId.ToString() });
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(requestCount, handler.Requests.Count);
    }

    [Fact]
    public async Task MissingAntiforgeryAndWrongRoleDoNotReachAI()
    {
        var handler = new Handler(); using var f = await Fixture(handler); await Materials(f); using var student = await f.StudentAsync(); using var teacher = await f.TeacherAsync(); using var anonymous = f.App.NewClient();
        var route = $"/StudentCourses/SearchSources/{f.CourseAId}";
        Assert.Equal(HttpStatusCode.BadRequest, (await student.PostAsync(route, new FormUrlEncodedContent(new Dictionary<string,string>{{"question","Test"}}))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await teacher.PostAsync(route, new FormUrlEncodedContent(new Dictionary<string,string>()))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.PostAsync(route, new FormUrlEncodedContent(new Dictionary<string,string>()))).StatusCode); Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TutorConversationPersistsAcrossNewSessionRedirectsAfterPostAndSendsHistoryOnFollowUp()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        var tutorCalls = 0;
        handler.Reply = (path, _, _) =>
        {
            if (path == "/rag/retrieve")
                return Task.FromResult(Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "chunk-sql", "INNER JOIN ve LEFT JOIN temel SQL join türleridir.") } }));
            tutorCalls++;
            return Task.FromResult(tutorCalls == 1
                ? Json(new { status = "answered", explanation = "SQL join türleri INNER JOIN ve LEFT JOIN olarak iki temel yöntemle incelenebilir.", next_step = "Önce INNER JOIN örneğini incele.", citations = new[] { "s1" } })
                : Json(new { status = "answered", explanation = "İkinci yöntem olan LEFT JOIN sol tablodaki tüm satırları korur.", next_step = "İki tablo ile LEFT JOIN dene.", citations = new[] { "s1" } }));
        };

        var firstResponse = await Ask(student, f.CourseAId, "SQL join türlerini anlat", tutor: true);
        var firstHtml = await FollowTutorRedirectAsync(student, firstResponse, f.CourseAId);
        var firstDecoded = WebUtility.HtmlDecode(firstHtml);
        Assert.Contains("SQL join türlerini anlat", firstDecoded);
        Assert.Contains("INNER JOIN ve LEFT JOIN", firstDecoded);
        Assert.Matches(new Regex("<textarea[^>]*name=\"question\"[^>]*></textarea>"), firstHtml);
        Assert.Contains("name=\"submissionId\"", firstHtml);

        var secondResponse = await Ask(student, f.CourseAId, "İkinci yöntemi biraz daha açıklar mısın?", tutor: true, tokenPage: $"/StudentCourses/Tutor/{f.CourseAId}");
        var secondHtml = WebUtility.HtmlDecode(await FollowTutorRedirectAsync(student, secondResponse, f.CourseAId));
        Assert.Contains("İkinci yöntem olan LEFT JOIN", secondHtml);

        var tutorPayloads = handler.Requests.Where(r => r.Path == "/tutor/answer").ToList();
        Assert.Equal(2, tutorPayloads.Count);
        using var firstPayload = JsonDocument.Parse(tutorPayloads[0].Body);
        Assert.Equal(0, firstPayload.RootElement.GetProperty("history").GetArrayLength());

        using var secondPayload = JsonDocument.Parse(tutorPayloads[1].Body);
        Assert.Equal("İkinci yöntemi biraz daha açıklar mısın?", secondPayload.RootElement.GetProperty("question").GetString());
        var history = secondPayload.RootElement.GetProperty("history");
        Assert.Equal(1, history.GetArrayLength());
        Assert.Equal("SQL join türlerini anlat", history[0].GetProperty("question").GetString());
        Assert.Equal("SQL join türleri INNER JOIN ve LEFT JOIN olarak iki temel yöntemle incelenebilir.", history[0].GetProperty("answer").GetString());

        // Reopen in a completely new authenticated session
        using var freshSession = await f.StudentAsync();
        var courseDetails = await freshSession.GetStringAsync($"/StudentCourses/Details/{f.CourseAId}");
        Assert.Contains($"/StudentCourses/Tutor/{f.CourseAId}", courseDetails);
        Assert.Contains("Open AI Tutor history (2)", courseDetails);

        var reopened = WebUtility.HtmlDecode(await freshSession.GetStringAsync($"/StudentCourses/Tutor/{f.CourseAId}"));
        var firstIdx = reopened.IndexOf("SQL join türlerini anlat", StringComparison.Ordinal);
        var secondIdx = reopened.IndexOf("İkinci yöntemi biraz daha açıklar mısın?", StringComparison.Ordinal);
        Assert.True(firstIdx > 0 && secondIdx > firstIdx, "Saved turns must render in chronological order.");
        Assert.Contains("İkinci yöntem olan LEFT JOIN", reopened);
    }

    [Fact]
    public async Task FollowUpQuestionAddsLimitedPreviousContextToMaterialRetrievalButNeverToWebSearch()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        await f.ReadAsync(async db =>
        {
            await db.Courses.Where(c => c.Id == f.CourseAId).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.AllowSharedMaterialSearch, true)
                .SetProperty(c => c.AllowWebSearch, true));
            await db.CourseMaterials.Where(m => m.Id == ids.Foreign)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsShared, true));
            return true;
        });

        var turn = 0;
        handler.Reply = (path, _, _) =>
        {
            if (path == "/rag/retrieve")
            {
                return Task.FromResult(turn == 0
                    ? Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "c1", "SQL join notları.") } })
                    : Json(new { course_id = f.CourseAId, results = Array.Empty<object>() }));
            }
            if (path == "/rag/retrieve-shared")
                return Task.FromResult(Json(new { course_id = f.CourseAId, results = Array.Empty<object>() }));
            if (path == "/web/search")
                return Task.FromResult(Json(new
                {
                    results = new[]
                    {
                        new { source_type = "web", title = "SQL Join Guide", url = "https://example.edu/sql-join", text = "LEFT JOIN keeps unmatched left rows.", score = .88, retrieved_at = "2026-12-10T10:00:00Z" }
                    }
                }));
            turn++;
            return Task.FromResult(Json(new
            {
                status = "answered",
                explanation = turn == 1 ? "INNER JOIN ve LEFT JOIN açıklanır." : "LEFT JOIN örneği verilir.",
                next_step = "Bir sorgu dene.",
                citations = new[] { "s1" }
            }));
        };

        var r1 = await Ask(student, f.CourseAId, "SQL join türlerini anlat", tutor: true);
        await FollowTutorRedirectAsync(student, r1, f.CourseAId);

        var r2 = await Ask(student, f.CourseAId, "İkinci türü örnekler misin?", tutor: true);
        await FollowTutorRedirectAsync(student, r2, f.CourseAId);

        var courseRetrieval2 = handler.Requests.Where(r => r.Path == "/rag/retrieve").ElementAt(1);
        using (var doc = JsonDocument.Parse(courseRetrieval2.Body))
        {
            var q = doc.RootElement.GetProperty("question").GetString()!;
            Assert.Contains("İkinci türü örnekler misin?", q);
            Assert.Contains("SQL join türlerini anlat", q);
        }

        var sharedRetrieval2 = handler.Requests.Single(r => r.Path == "/rag/retrieve-shared");
        using (var doc = JsonDocument.Parse(sharedRetrieval2.Body))
        {
            var q = doc.RootElement.GetProperty("question").GetString()!;
            Assert.Contains("İkinci türü örnekler misin?", q);
            Assert.Contains("SQL join türlerini anlat", q);
        }

        var webSearch2 = handler.Requests.Single(r => r.Path == "/web/search");
        using (var doc = JsonDocument.Parse(webSearch2.Body))
        {
            var q = doc.RootElement.GetProperty("query").GetString()!;
            Assert.Equal("İkinci türü örnekler misin?", q);
            Assert.DoesNotContain("SQL join", q);
            Assert.DoesNotContain("INNER JOIN", q);
        }

        // Independent question must NOT carry previous question into material retrieval
        var r3 = await Ask(student, f.CourseAId, "Birincil anahtar nedir?", tutor: true);
        await FollowTutorRedirectAsync(student, r3, f.CourseAId);
        var courseRetrieval3 = handler.Requests.Where(r => r.Path == "/rag/retrieve").ElementAt(2);
        using (var doc = JsonDocument.Parse(courseRetrieval3.Body))
        {
            Assert.Equal("Birincil anahtar nedir?", doc.RootElement.GetProperty("question").GetString());
        }
    }

    [Fact]
    public async Task TutorHistoryIsIsolatedByStudentCourseAssignmentAndBlockedWhenUnenrolled()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f);
        using var studentA = await f.StudentAsync();
        using var studentB = await f.StudentAsync(other: true);
        using var teacher = await f.TeacherAsync();
        using var anonymous = f.App.NewClient();

        handler.Reply = (path, _, _) => Task.FromResult(path == "/rag/retrieve"
            ? Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "c1", "Course source") } })
            : Json(new { status = "answered", explanation = "Scoped explanation.", next_step = "Scoped next step.", citations = new[] { "s1" } }));

        await FollowTutorRedirectAsync(studentA, await Ask(studentA, f.CourseAId, "Course-only secret question", tutor: true), f.CourseAId);
        await FollowTutorRedirectAsync(studentA,
            await Ask(studentA, f.CourseAId, "Assignment-A secret question", tutor: true, tokenPage: $"/StudentWork/Details/{f.AssignmentAId}", extras: new() { ["assignmentId"] = f.AssignmentAId.ToString() }),
            f.CourseAId, f.AssignmentAId);
        await FollowTutorRedirectAsync(studentA,
            await Ask(studentA, f.CourseAId, "Fresh-assignment secret question", tutor: true, tokenPage: $"/StudentWork/Details/{f.FreshAssignmentId}", extras: new() { ["assignmentId"] = f.FreshAssignmentId.ToString() }),
            f.CourseAId, f.FreshAssignmentId);

        // Course scope vs Assignment scopes are completely isolated
        var courseHtml = await studentA.GetStringAsync($"/StudentCourses/Tutor/{f.CourseAId}");
        Assert.Contains("Course-only secret question", courseHtml);
        Assert.DoesNotContain("Assignment-A secret question", courseHtml);
        Assert.DoesNotContain("Fresh-assignment secret question", courseHtml);

        var assignmentAHtml = await studentA.GetStringAsync($"/StudentCourses/Tutor/{f.CourseAId}?assignmentId={f.AssignmentAId}");
        Assert.Contains("Assignment-A secret question", assignmentAHtml);
        Assert.DoesNotContain("Course-only secret question", assignmentAHtml);
        Assert.DoesNotContain("Fresh-assignment secret question", assignmentAHtml);
        Assert.Contains($"name=\"assignmentId\" value=\"{f.AssignmentAId}\"", assignmentAHtml);

        var assignmentDetails = await studentA.GetStringAsync($"/StudentWork/Details/{f.AssignmentAId}");
        Assert.Contains($"/StudentCourses/Tutor/{f.CourseAId}?assignmentId={f.AssignmentAId}", assignmentDetails);
        Assert.Contains("Open AI Tutor history (1)", assignmentDetails);

        // Another student in the SAME course cannot see Student A's conversation or inherit history
        var studentBHtml = await studentB.GetStringAsync($"/StudentCourses/Tutor/{f.CourseAId}");
        Assert.DoesNotContain("Course-only secret question", studentBHtml);
        Assert.Contains("No AI Tutor messages yet", studentBHtml);

        await FollowTutorRedirectAsync(studentB, await Ask(studentB, f.CourseAId, "Student B own question", tutor: true), f.CourseAId);
        using var studentBTutorPayload = JsonDocument.Parse(handler.Requests.Last(r => r.Path == "/tutor/answer").Body);
        Assert.Equal(0, studentBTutorPayload.RootElement.GetProperty("history").GetArrayLength());

        // Foreign course, foreign assignment, teacher, and anonymous are blocked
        Assert.Equal(HttpStatusCode.NotFound, (await studentA.GetAsync($"/StudentCourses/Tutor/{f.CourseBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await studentA.GetAsync($"/StudentCourses/Tutor/{f.CourseAId}?assignmentId={f.AssignmentBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await teacher.GetAsync($"/StudentCourses/Tutor/{f.CourseAId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync($"/StudentCourses/Tutor/{f.CourseAId}")).StatusCode);

        // Unenrolled student cannot reopen previously saved history
        await f.ReadAsync(db => db.StudentCourses.Where(e => e.CourseId == f.CourseAId && e.StudentId == f.StudentAId).ExecuteDeleteAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await studentA.GetAsync($"/StudentCourses/Tutor/{f.CourseAId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await studentA.GetAsync($"/StudentCourses/Tutor/{f.CourseAId}?assignmentId={f.AssignmentAId}")).StatusCode);
    }

    [Fact]
    public async Task SearchSourcesWithoutTutorDoesNotCreateConversationHistory()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = (_, _, _) => Task.FromResult(Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "chunk-1") } }));

        var response = await Ask(student, f.CourseAId, "Just search sources", tutor: false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, await f.ReadAsync(db => db.TutorTurns.CountAsync()));
    }

    [Fact]
    public async Task DuplicateAndConcurrentSubmissionsNeverCreateDuplicateOrStaleTurns()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = (path, _, _) => Task.FromResult(path == "/rag/retrieve"
            ? Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "c1", "Course source") } })
            : Json(new { status = "answered", explanation = "Answer once.", next_step = "Try it.", citations = new[] { "s1" } }));

        // 1) Sequential duplicate submissionId skips AI and returns redirect without adding a second row
        var subId = "same-submission-id-1";
        var first = await Ask(student, f.CourseAId, "First question", tutor: true, extras: new() { ["submissionId"] = subId });
        await FollowTutorRedirectAsync(student, first, f.CourseAId);
        var aiCallsAfterFirst = handler.Requests.Count;

        var duplicate = await Ask(student, f.CourseAId, "First question", tutor: true, extras: new() { ["submissionId"] = subId });
        await FollowTutorRedirectAsync(student, duplicate, f.CourseAId);
        Assert.Equal(aiCallsAfterFirst, handler.Requests.Count);
        Assert.Equal(1, await f.ReadAsync(db => db.TutorTurns.CountAsync()));

        // 2) Concurrent identical submissionId (double-submit race)
        var bothEnteredDup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredDupCount = 0;
        handler.Reply = async (path, _, _) =>
        {
            if (path == "/rag/retrieve")
                return Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "c1", "Course source") } });
            if (Interlocked.Increment(ref enteredDupCount) == 2)
                bothEnteredDup.TrySetResult();
            await releaseDup.Task;
            return Json(new { status = "answered", explanation = "Concurrent same sub.", next_step = "Try it.", citations = new[] { "s1" } });
        };

        var dupConcurrentSub = "concurrent-dup-sub-2";
        var dupTask1 = Ask(student, f.CourseAId, "Double click question", tutor: true, extras: new() { ["submissionId"] = dupConcurrentSub });
        var dupTask2 = Ask(student, f.CourseAId, "Double click question", tutor: true, extras: new() { ["submissionId"] = dupConcurrentSub });
        await bothEnteredDup.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseDup.TrySetResult();
        var dupResults = await Task.WhenAll(dupTask1, dupTask2);
        Assert.All(dupResults, r => Assert.Equal(HttpStatusCode.Redirect, r.StatusCode));
        Assert.Equal(2, await f.ReadAsync(db => db.TutorTurns.CountAsync()));

        // 3) Concurrent DIFFERENT submissionIds on the same conversation version: winner saves, loser gets 409 Conflict without saving stale answer
        var bothEnteredRace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredRaceCount = 0;
        handler.Reply = async (path, body, _) =>
        {
            if (path == "/rag/retrieve")
                return Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "c1", "Course source") } });
            if (Interlocked.Increment(ref enteredRaceCount) == 2)
                bothEnteredRace.TrySetResult();
            await releaseRace.Task;
            return Json(new { status = "answered", explanation = "Race answer.", next_step = "Try it.", citations = new[] { "s1" } });
        };

        var raceTask1 = Ask(student, f.CourseAId, "Concurrent question A", tutor: true, extras: new() { ["submissionId"] = "race-sub-a" });
        var raceTask2 = Ask(student, f.CourseAId, "Concurrent question B", tutor: true, extras: new() { ["submissionId"] = "race-sub-b" });
        await bothEnteredRace.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseRace.TrySetResult();
        var raceResults = await Task.WhenAll(raceTask1, raceTask2);

        Assert.Single(raceResults, r => r.StatusCode == HttpStatusCode.Redirect);
        var conflict = Assert.Single(raceResults, r => r.StatusCode == HttpStatusCode.Conflict);
        var conflictHtml = await conflict.Content.ReadAsStringAsync();
        Assert.Contains("updated by another request", conflictHtml);
        Assert.Equal(3, await f.ReadAsync(db => db.TutorTurns.CountAsync()));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("http-error")]
    [InlineData("invalid-json")]
    [InlineData("invalid-status")]
    [InlineData("invented-citation")]
    [InlineData("revoked-enrollment")]
    public async Task TutorFailureNeverPersistsHalfRecord(string failureKind)
    {
        var handler = new Handler(); using var f = await Fixture(handler, shortTimeout: failureKind == "timeout");
        var ids = await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = async (path, _, token) =>
        {
            if (path == "/rag/retrieve")
                return Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "c1", "Course source") } });
            if (failureKind == "timeout")
                await Task.Delay(Timeout.Infinite, token);
            if (failureKind == "revoked-enrollment")
            {
                await f.ReadAsync(db => db.StudentCourses.Where(e => e.CourseId == f.CourseAId && e.StudentId == f.StudentAId).ExecuteDeleteAsync());
                return Json(new { status = "answered", explanation = "Valid answer.", next_step = "Next.", citations = new[] { "s1" } });
            }
            return failureKind switch
            {
                "http-error" => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("upstream failure") },
                "invalid-json" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not-json") },
                "invalid-status" => Json(new { status = "unknown_status", explanation = "Text", next_step = "Next", citations = new[] { "s1" } }),
                _ => Json(new { status = "answered", explanation = "Text", next_step = "Next", citations = new[] { "s99" } })
            };
        };

        var response = await Ask(student, f.CourseAId, "Will this fail?", tutor: true);
        Assert.Equal(failureKind == "revoked-enrollment" ? HttpStatusCode.NotFound : HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(0, await f.ReadAsync(db => db.TutorTurns.CountAsync()));
    }

    [Fact]
    public async Task RevokedCourseAndSharedMaterialsAreHiddenWhenReopeningHistory()
    {
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        await f.ReadAsync(async db =>
        {
            await db.Courses.Where(c => c.Id == f.CourseAId).ExecuteUpdateAsync(s => s.SetProperty(c => c.AllowSharedMaterialSearch, true));
            await db.CourseMaterials.Where(m => m.Id == ids.Foreign).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsShared, true));
            return true;
        });

        var call = 0;
        handler.Reply = (path, _, _) =>
        {
            if (path == "/rag/retrieve")
            {
                call++;
                return Task.FromResult(call == 1
                    ? Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "c1", "Course text") } })
                    : Json(new { course_id = f.CourseAId, results = Array.Empty<object>() }));
            }
            if (path == "/rag/retrieve-shared")
                return Task.FromResult(Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseBId, ids.Foreign, "sh1", "Shared text") } }));
            return Task.FromResult(Json(new { status = "answered", explanation = call == 1 ? "Course answer" : "Shared answer", next_step = "Next step", citations = new[] { "s1" } }));
        };

        await FollowTutorRedirectAsync(student, await Ask(student, f.CourseAId, "Q1", tutor: true), f.CourseAId);
        var beforeRevoke = await FollowTutorRedirectAsync(student, await Ask(student, f.CourseAId, "Q2", tutor: true), f.CourseAId);
        Assert.Contains("allowed-notes.txt", beforeRevoke);
        Assert.Contains($"/CourseMaterials/Download/{ids.Ready}", beforeRevoke);
        Assert.Contains("foreign-secret.txt", beforeRevoke);

        // Revoke access: mark course material Failed and unshare shared material
        await f.ReadAsync(async db =>
        {
            await db.CourseMaterials.Where(m => m.Id == ids.Ready).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MaterialStatus.Failed));
            await db.CourseMaterials.Where(m => m.Id == ids.Foreign).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsShared, false));
            return true;
        });

        var afterRevoke = await student.GetStringAsync($"/StudentCourses/Tutor/{f.CourseAId}");
        Assert.Contains("Course answer", afterRevoke);
        Assert.Contains("Shared answer", afterRevoke);
        Assert.DoesNotContain("allowed-notes.txt", afterRevoke);
        Assert.DoesNotContain($"/CourseMaterials/Download/{ids.Ready}", afterRevoke);
        Assert.DoesNotContain("foreign-secret.txt", afterRevoke);
        Assert.DoesNotContain("Shared from Beta-private-course", afterRevoke);
    }

    [Fact]
    public async Task HistoryWindowRespectsThreePairLimitAndThreeThousandUtf8ByteBudgetOnUnicodeBoundaries()
    {
        var turns = new List<TutorTurn>
        {
            new() { Sequence = 1, Question = "Oldest question", Explanation = "Oldest answer" },
            new() { Sequence = 2, Question = "Soru 2", Explanation = new string('ğ', 800) },
            new() { Sequence = 3, Question = "Soru 3", Explanation = new string('ş', 800) },
            new() { Sequence = 4, Question = "En yeni soru 📘", Explanation = new string('İ', 500) }
        };

        var history = TutorConversationService.BuildHistory(turns);
        Assert.InRange(history.Count, 1, 3);
        Assert.DoesNotContain(history, h => h.Question == "Oldest question");
        Assert.Equal("En yeni soru 📘", history.Last().Question);
        var totalBytes = history.Sum(h => Encoding.UTF8.GetByteCount(h.Question) + Encoding.UTF8.GetByteCount(h.Answer));
        Assert.True(totalBytes <= TutorConversationService.MaxHistoryUtf8Bytes, $"Expected <= 3000 UTF-8 bytes, got {totalBytes}.");

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        foreach (var item in history)
        {
            Assert.Equal(item.Question, strictUtf8.GetString(strictUtf8.GetBytes(item.Question)));
            Assert.Equal(item.Answer, strictUtf8.GetString(strictUtf8.GetBytes(item.Answer)));
        }

        // Also verify over HTTP that 4 turns send at most the latest 3 in chronological order with only question/answer fields
        var handler = new Handler(); using var f = await Fixture(handler); var ids = await Materials(f); using var student = await f.StudentAsync();
        handler.Reply = (path, _, _) => Task.FromResult(path == "/rag/retrieve"
            ? Json(new { course_id = f.CourseAId, results = new[] { Hit(f.CourseAId, ids.Ready, "c1", "RAW_CHUNK_NEVER_IN_HISTORY") } })
            : Json(new { status = "answered", explanation = "Kısa yanıt.", next_step = "Sonraki adım.", citations = new[] { "s1" } }));

        for (var i = 1; i <= 5; i++)
        {
            await FollowTutorRedirectAsync(student, await Ask(student, f.CourseAId, $"Soru {i}", tutor: true), f.CourseAId);
        }

        var fifthTutorBody = handler.Requests.Where(r => r.Path == "/tutor/answer").ElementAt(4).Body;
        using var doc = JsonDocument.Parse(fifthTutorBody);
        var sentHistory = doc.RootElement.GetProperty("history");
        Assert.Equal(3, sentHistory.GetArrayLength());
        Assert.Equal(new[] { "Soru 2", "Soru 3", "Soru 4" }, sentHistory.EnumerateArray().Select(e => e.GetProperty("question").GetString()));
        foreach (var entry in sentHistory.EnumerateArray())
        {
            var props = entry.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
            Assert.Equal(new[] { "answer", "question" }, props);
            Assert.DoesNotContain("RAW_CHUNK_NEVER_IN_HISTORY", entry.GetRawText());
        }
    }

    [Fact]
    public async Task NoSourceAndGuidanceOnlyRepliesArePersistedAsValidTurns()
    {
        var handler = new Handler(); using var f = await Fixture(handler); using var student = await f.StudentAsync();
        var step = 0;
        handler.Reply = (path, _, _) =>
        {
            step++;
            return Task.FromResult(step == 1
                ? Json(new { status = "no_source", explanation = "Bu soru için uygun ders kaynağı bulunamadı.", next_step = "Materyal eklenmesini iste.", citations = Array.Empty<string>() })
                : Json(new { status = "guidance_only", explanation = "Ödevi birlikte adımlara ayıralım.", next_step = "İlk adımı kendin dene.", citations = Array.Empty<string>() }));
        };

        await FollowTutorRedirectAsync(student, await Ask(student, f.CourseAId, "Kaynak dışı soru", tutor: true), f.CourseAId);
        var html = WebUtility.HtmlDecode(await FollowTutorRedirectAsync(student, await Ask(student, f.CourseAId, "Ödevimin tamamını yaz", tutor: true), f.CourseAId));

        Assert.Contains("Bu soru için uygun ders kaynağı bulunamadı.", html);
        Assert.Contains("Ödevi birlikte adımlara ayıralım.", html);
        var saved = await f.ReadAsync(db => db.TutorTurns.AsNoTracking().OrderBy(t => t.Sequence).ToListAsync());
        Assert.Equal(new[] { "no_source", "guidance_only" }, saved.Select(t => t.Status));
        Assert.All(saved, t => Assert.Equal("[]", t.CitationsJson));
    }
}

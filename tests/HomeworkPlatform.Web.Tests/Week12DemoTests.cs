using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Security;
using HomeworkPlatform.Web.Services.AI;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomeworkPlatform.Web.Tests;

public class Week12DemoTests
{
    private const string CourseName = "Demo: Python Practice";
    private const string AssignmentTitle = "Sum Positive Scores";
    private const string Instructions = "Write sum_positive_scores(scores) to add only strictly positive integers. Return 0 when no values qualify.";
    private const string Feedback = "Filter out negative scores before summing and test an empty list.";
    private const string FeedbackDraft = "Review the positive-score filter.";
    private const string FindingTitle = "Negative scores are included";
    private const string DemoTeacher = "week12-teacher@example.test";
    private const string DemoStudent = "week12-student@example.test";
    private const string NotesName = "positive-scores-notes.txt";
    private const string ZipName = "positive-scores-submission.zip";

    [Fact]
    public async Task TeacherCanRunTheDemoFromCourseCreationToFinalGrade()
    {
        var liveUrl = Environment.GetEnvironmentVariable("EDUPILOT_WEEK12_LIVE_AI_URL");
        var useLiveService = !string.IsNullOrWhiteSpace(liveUrl);
        if (useLiveService)
        {
            if (!Uri.TryCreate(liveUrl, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback
                || endpoint.Scheme is not ("http" or "https") || endpoint.AbsolutePath != "/"
                || endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0)
                throw new InvalidOperationException("Use the base URL of an isolated local Python service.");
            using var healthClient = new HttpClient { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(10) };
            using var api = JsonDocument.Parse(await healthClient.GetStringAsync("openapi.json"));
            Assert.True(api.RootElement.GetProperty("paths").TryGetProperty("/api/v1/submission-analyses", out _),
                "The local Python service does not expose POST /api/v1/submission-analyses.");
        }

        using var demoService = new DemoService();
        using var app = new AuthWebApplicationFactory
        {
            ConfigureServices = services =>
            {
                if (useLiveService)
                    services.Configure<AIServiceOptions>(options => { options.BaseUrl = liveUrl!; options.TimeoutSeconds = 120; });
                else
                    services.AddHttpClient<AIServiceClient>().ConfigurePrimaryHttpMessageHandler(() => demoService);
            }
        };
        using var teacher = app.NewClient();
        using var student = app.NewClient();
        teacher.Timeout = TimeSpan.FromMinutes(3);
        using (var scope = app.Services.CreateScope())
        {
            var provisioner = scope.ServiceProvider.GetRequiredService<TeacherProvisioner>();
            Assert.True((await provisioner.ProvisionAsync(DemoTeacher, FormClient.TestPassword)).Success);
        }
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.LoginAsync(teacher, DemoTeacher)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.CreateAccountAndLoginAsync(student, DemoStudent)).StatusCode);

        var courseId = await RedirectId(await FormClient.PostAsync(teacher, "/Courses/Create", new()
        {
            ["Name"] = CourseName, ["Description"] = "Filter and add scores in Python.",
            ["GradeLevel"] = "10", ["IsActive"] = "true"
        }));
        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/StudentCourses/Details/{courseId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, $"/Courses/Enroll/{courseId}",
            new() { ["Email"] = DemoStudent }, $"/Courses/Details/{courseId}")).StatusCode);
        Assert.Contains(CourseName, await student.GetStringAsync($"/StudentCourses/Details/{courseId}"));

        var materials = $"/CourseMaterials?courseId={courseId}";
        Assert.Equal(HttpStatusCode.Redirect, (await UploadAsync(teacher,
            $"/CourseMaterials/Upload?courseId={courseId}", materials, NotesName)).StatusCode);
        var materialsPage = await teacher.GetStringAsync(materials);
        Assert.Contains(NotesName, materialsPage);
        Assert.Contains("Ready", materialsPage);

        // Saving the manual assignment publishes it through the normal teacher form.
        var assignmentId = await RedirectId(await FormClient.PostAsync(teacher, $"/Assignments/Create?courseId={courseId}", new()
        {
            ["Title"] = AssignmentTitle, ["Description"] = Instructions,
            ["DueDate"] = DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        }));
        Assert.Contains(AssignmentTitle, await student.GetStringAsync($"/StudentWork/Details/{assignmentId}"));

        var submissionForm = $"/Submissions/Create?assignmentId={assignmentId}";
        var submissionId = await RedirectId(await UploadAsync(student, submissionForm, submissionForm, ZipName));
        var review = $"/Assignments/Submission/{submissionId}";
        Assert.Contains(ZipName, await teacher.GetStringAsync(review));
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher,
            $"/Assignments/AnalyzeSubmission/{submissionId}", new(), review)).StatusCode);
        var analysis = await WaitForCompletedAnalysisAsync(teacher, submissionId, useLiveService);

        var analytics = await teacher.GetStringAsync($"/Teacher/Analytics?courseId={courseId}");
        Assert.Contains("Completed analyses", analytics);
        using var report = JsonDocument.Parse(await teacher.GetStringAsync($"/Teacher/AnalyticsData?courseId={courseId}"));
        Assert.Equal(1, report.RootElement.GetProperty("submissions").GetInt32());
        Assert.Equal(1, report.RootElement.GetProperty("completed").GetInt32());
        Assert.Equal(0, report.RootElement.GetProperty("partial").GetInt32());
        Assert.Contains("solution.py:2", analysis);
        Assert.Contains("data-analysis-prefill=\"feedback\"", analysis);
        Assert.Matches("data-suggested-grade=\"(?:[0-9]|[1-9][0-9])\"", analysis);
        if (!useLiveService)
        {
            Assert.Contains(FindingTitle, analysis);
            Assert.Contains(FeedbackDraft, analysis);
            Assert.Contains("data-suggested-grade=\"50\"", analysis);
            var issue = Assert.Single(report.RootElement.GetProperty("commonIssues").EnumerateArray());
            Assert.Equal("requirements", issue.GetProperty("category").GetString());
            Assert.Equal(1, issue.GetProperty("count").GetInt32());
        }

        var beforeGrade = await student.GetStringAsync($"/Submissions/Details/{submissionId}");
        Assert.Contains("Awaiting review", beforeGrade);
        Assert.DoesNotContain(FeedbackDraft, beforeGrade);
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, $"/Assignments/Review/{submissionId}",
            new() { ["Grade"] = "80", ["Feedback"] = Feedback }, review)).StatusCode);
        var afterGrade = await student.GetStringAsync($"/Submissions/Details/{submissionId}");
        Assert.Contains("<b>80</b>", afterGrade);
        Assert.Contains(Feedback, afterGrade);
        Assert.DoesNotContain(FeedbackDraft, afterGrade);
        using var finalScope = app.Services.CreateScope();
        var db = finalScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(MaterialStatus.Ready, (await db.CourseMaterials.SingleAsync()).Status);
        Assert.Equal(80, (await db.Submissions.SingleAsync()).TeacherGrade);
        var storedAnalysis = await db.AIAnalyses.SingleAsync();
        Assert.Equal(AnalysisStatus.Completed, storedAnalysis.Status);
        if (!useLiveService)
        {
            Assert.Equal(50, storedAnalysis.SuggestedGrade);
            Assert.Equal(FeedbackDraft, storedAnalysis.FeedbackDraft);
        }
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string action, string page, string name)
    {
        var html = await client.GetStringAsync(page);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(token.Success, $"Antiforgery field missing on {page}.");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(WebUtility.HtmlDecode(token.Groups[1].Value)), "__RequestVerificationToken");
        var file = Path.Combine(AppContext.BaseDirectory, "TestData", "week12", name);
        form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(file)), "upload", name);
        return await client.PostAsync(action, form);
    }

    private static async Task<int> RedirectId(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.Redirect,
                $"Expected a redirect, got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            return int.Parse(response.Headers.Location!.OriginalString.Split('/').Last(), CultureInfo.InvariantCulture);
        }
    }

    private static async Task<string> WaitForCompletedAnalysisAsync(HttpClient teacher, int submissionId, bool live)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(live ? 150 : 20));
        var route = $"/Assignments/SubmissionAnalysisStatus/{submissionId}";
        while (true)
        {
            var status = await teacher.GetStringAsync(route, timeout.Token);
            if (status.Contains("</strong> Completed", StringComparison.Ordinal)) return status;
            Assert.DoesNotContain("</strong> Failed", status);
            Assert.DoesNotContain("</strong> Partial", status);
            await Task.Delay(250, timeout.Token);
        }
    }

    private sealed class DemoService : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.AbsolutePath switch
            {
                "/documents/process" => await ProcessMaterialAsync(request, ct),
                "/api/v1/submission-analyses" => await AnalyzeAsync(request, ct),
                _ => throw new InvalidOperationException($"Unexpected demo request: {request.RequestUri.AbsolutePath}")
            };

        private static async Task<HttpResponseMessage> ProcessMaterialAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var parts = Assert.IsType<MultipartFormDataContent>(request.Content);
            Task<string> Value(string name) => parts.Single(part => part.Headers.ContentDisposition?.Name?.Trim('"') == name)
                .ReadAsStringAsync(ct);
            var course = int.Parse(await Value("course_id"), CultureInfo.InvariantCulture);
            var material = int.Parse(await Value("material_id"), CultureInfo.InvariantCulture);
            var level = await Value("education_level");
            var grade = int.Parse(await Value("grade_level"), CultureInfo.InvariantCulture);
            Assert.Contains("[5, -2, 0, 3] returns 8.", await Value("file"));
            return Json(new
            {
                material_id = material, chunk_count = 1, embedding_model = "demo-embedding", embedding_dimensions = 3,
                chunks = new[] { new { course_id = course, material_id = material, education_level = level,
                    grade_level = grade, page_number = 1, chunk_id = "demo-chunk" } }
            });
        }

        private static async Task<HttpResponseMessage> AnalyzeAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = payload.RootElement;
            var assignment = root.GetProperty("assignment");
            Assert.Equal(Instructions, assignment.GetProperty("description").GetString());
            var requirementId = assignment.GetProperty("requirements")[0].GetProperty("requirement_id").GetString();
            var source = Assert.Single(root.GetProperty("source_files").EnumerateArray());
            Assert.Equal("solution.py", source.GetProperty("path").GetString());
            Assert.Contains("return sum(scores)", source.GetProperty("content").GetString());
            var agents = root.GetProperty("requested_agents").EnumerateArray().Select(agent => agent.GetString()).ToArray();
            Assert.Equal(new[] { "requirement", "code_review", "security", "judge", "feedback" }, agents);
            var evidence = new[] { new { file_path = "solution.py", line_start = 2, line_end = 2, excerpt = "    return sum(scores)" } };
            return Json(new
            {
                contract_version = "1.0.0", request_id = root.GetProperty("request_id").GetString(), analysis_id = "demo-run",
                submission_id = root.GetProperty("submission_id").GetInt32(), status = "completed",
                agent_runs = agents.Select(agent => new { agent_type = agent, status = "completed" }).ToArray(),
                requirement_results = new[] { new { requirement_id = requirementId, status = "partially_met",
                    explanation = "The method sums all scores.", evidence, finding_ids = new[] { "demo-finding" } } },
                findings = new[] { new { finding_id = "demo-finding", agent_type = "requirement", category = "requirements",
                    severity = "medium", status = "needs_review", requirement_id = requirementId, title = FindingTitle,
                    description = "Negative inputs are added to the total.", evidence, suggestion = Feedback,
                    contributing_agents = new[] { "requirement" } } },
                overall_summary = "Filter the scores before summing.",
                feedback_draft = FeedbackDraft, suggested_grade = 50,
                metadata = new { model_versions = new[] { new { name = "week12-demo-response" } } }
            });
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}

using System.IO.Compression;
using System.Net;
using System.Text.Json;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Services.AI;
using HomeworkPlatform.Web.Services.Files;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomeworkPlatform.Web.Tests;

public class SubmissionAnalysisTests
{
    [Fact]
    public async Task TeacherQueuesOneAnalysisAndSeesCompletedAfterValidatedResponse()
    {
        var requestReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AnalysisHandler(async (path, body, token) =>
        {
            Assert.Equal("/api/v1/submission-analyses", path);
            requestReceived.TrySetResult(body);
            await releaseResponse.Task.WaitAsync(token);
            return Reply(body);
        });
        using var fixture = await CreateFixture(handler);
        await AttachZip(fixture);
        using var teacher = await fixture.TeacherAsync();
        var id = fixture.SubmissionAId;
        var page = $"/Assignments/Submission/{id}";
        var action = $"/Assignments/AnalyzeSubmission/{id}";
        var statusPage = $"/Assignments/SubmissionAnalysisStatus/{id}";
        try
        {
            Assert.Contains("Start analysis", await teacher.GetStringAsync(page));
            var first = await FormClient.PostAsync(teacher, action, new() { ["submissionId"] = fixture.SubmissionBId.ToString() }, page);
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
            var body = await requestReceived.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains("Running", await teacher.GetStringAsync(statusPage));
            Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, action, new(), page)).StatusCode);

            using var payload = JsonDocument.Parse(body);
            var root = payload.RootElement;
            Assert.Equal(id, root.GetProperty("submission_id").GetInt32());
            Assert.Equal(new[] { "requirement", "code_review", "security", "judge", "feedback" },
                root.GetProperty("requested_agents").EnumerateArray().Select(agent => agent.GetString()));
            var assignment = root.GetProperty("assignment");
            Assert.Equal(fixture.AssignmentAId, assignment.GetProperty("assignment_id").GetInt32());
            Assert.Equal(fixture.CourseAId, assignment.GetProperty("course_id").GetInt32());
            Assert.Contains("Explain a key", assignment.GetProperty("requirements")[0].GetProperty("description").GetString());
            Assert.Equal(100m, assignment.GetProperty("rubric")[0].GetProperty("weight").GetDecimal());
            var file = Assert.Single(root.GetProperty("source_files").EnumerateArray());
            Assert.Equal("project/main.cs", file.GetProperty("path").GetString());
            Assert.Equal("class Program {}\n", file.GetProperty("content").GetString());
            Assert.Equal(2, root.GetProperty("source_manifest").GetProperty("omitted_files").GetArrayLength());
            Assert.DoesNotContain("private submission note", body);
        }
        finally
        {
            releaseResponse.TrySetResult();
        }

        var completed = await WaitForStatus(teacher, statusPage, "Completed");
        Assert.Contains("Review the input handling.", completed);
        Assert.Contains("project/main.cs:1", completed);
        Assert.DoesNotContain("class Program {}", completed);
        Assert.DoesNotContain("data-analysis-prefill", completed);
        var saved = Assert.Single(await fixture.ReadAsync(db => db.AIAnalyses.Include(a => a.Findings).ToListAsync()));
        Assert.Equal("qwen3:8b (sha256:test)", saved.ModelVersion);
        Assert.Equal("Review the input handling.", saved.OverallSummary);
        Assert.Null(saved.FeedbackDraft);
        Assert.Null(saved.SuggestedGrade);
        var finding = Assert.Single(saved.Findings);
        Assert.Equal("validation", finding.Category);
        Assert.Equal("needs_review", finding.Status);
        Assert.Equal("project/main.cs:1", finding.Evidence);
        Assert.Null(await fixture.ReadAsync(db => db.Submissions
            .Where(s => s.Id == id).Select(s => s.TeacherGrade).SingleAsync()));
        var folder = Path.Combine(fixture.App.DirectoryPath, "SubmissionFiles");
        Assert.Single(Directory.GetFiles(folder));
        Assert.Empty(Directory.GetDirectories(folder));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(null)]
    public async Task SuggestionsStayOnTheirAnalysisVersionAndDoNotPublishAReview(int? grade)
    {
        const string draft = "Explain <validation>.\nAdd one test.";
        using var handler = new AnalysisHandler((_, body, _) => Task.FromResult(Reply(body, suggestions: new()
        {
            ["feedback_draft"] = $" {draft} ", ["suggested_grade"] = grade
        })));
        using var fixture = await CreateFixture(handler);
        await AttachZip(fixture);
        using var teacher = await fixture.TeacherAsync();
        using var student = await fixture.StudentAsync();
        var id = fixture.SubmissionAId;
        var page = $"/Assignments/Submission/{id}";
        var action = $"/Assignments/AnalyzeSubmission/{id}";
        var status = $"/Assignments/SubmissionAnalysisStatus/{id}";

        using var queued = await FormClient.PostAsync(teacher, action, new() { ["renderPanel"] = "true" }, page);
        Assert.Equal(HttpStatusCode.OK, queued.StatusCode);
        var partial = await queued.Content.ReadAsStringAsync();
        Assert.Contains("data-analysis-state", partial);
        Assert.DoesNotContain("id=\"Feedback\"", partial);

        var completed = await WaitForStatus(teacher, status, "Completed");
        Assert.Contains("data-analysis-prefill=\"feedback\"", completed);
        Assert.Contains("Explain &lt;validation&gt;.", completed);
        if (grade.HasValue)
            Assert.Contains($"data-suggested-grade=\"{grade}\"", completed);
        else
            Assert.DoesNotContain("data-analysis-prefill=\"grade\"", completed);

        var analysis = Assert.Single(await fixture.ReadAsync(db => db.AIAnalyses.ToListAsync()));
        var submission = await fixture.ReadAsync(db => db.Submissions.SingleAsync(s => s.Id == id));
        Assert.Equal(submission.UpdatedAt, analysis.SubmissionVersion);
        Assert.Equal(draft, analysis.FeedbackDraft);
        Assert.Equal(grade, analysis.SuggestedGrade);
        Assert.Null(submission.TeacherFeedback);
        Assert.Null(submission.TeacherGrade);
        Assert.Null(submission.ReviewedAt);
        Assert.Contains("Awaiting review", await student.GetStringAsync($"/Submissions/Details/{id}"));

        // A failed manual save keeps attempted input; a later explicit save publishes only the teacher's values.
        var review = $"/Assignments/Review/{id}";
        using var invalid = await FormClient.PostAsync(teacher, review, new() { ["Grade"] = "101", ["Feedback"] = "My feedback" }, page);
        var invalidHtml = await invalid.Content.ReadAsStringAsync();
        Assert.Contains("value=\"101\"", invalidHtml);
        Assert.Contains(">My feedback</textarea>", invalidHtml);
        using var saved = await FormClient.PostAsync(teacher, review, new() { ["Grade"] = "74", ["Feedback"] = "My feedback" }, page);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var savedReview = await fixture.ReadAsync(db => db.Submissions.SingleAsync(s => s.Id == id));
        Assert.Equal("My feedback", savedReview.TeacherFeedback);
        Assert.Equal(74, savedReview.TeacherGrade);
        Assert.NotNull(savedReview.ReviewedAt);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Submissions.Where(s => s.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.UpdatedAt, submission.UpdatedAt.AddSeconds(1)));
        var stale = await teacher.GetStringAsync(status);
        Assert.Contains("earlier version of the submission", stale);
        Assert.DoesNotContain("data-analysis-prefill", stale);
        Assert.DoesNotContain("Explain &lt;validation&gt;.", stale);
        Assert.Equal(draft, (await db.AIAnalyses.SingleAsync()).FeedbackDraft);
    }

    [Theory]
    [InlineData("missing", "Failed", "endpoint is unavailable")]
    [InlineData("wrong-id", "Failed", "invalid analysis result")]
    [InlineData("unknown-evidence", "Failed", "invalid analysis result")]
    [InlineData("partial", "Partial", "Some analysis agents did not complete")]
    [InlineData("oversized-feedback", "Failed", "invalid analysis result")]
    [InlineData("negative-grade", "Failed", "invalid analysis result")]
    [InlineData("oversized-grade", "Failed", "invalid analysis result")]
    [InlineData("fractional-grade", "Failed", "invalid analysis result")]
    [InlineData("string-grade", "Failed", "invalid analysis result")]
    public async Task IncompleteServiceOutcomesAreVisible(string outcome, string status, string message)
    {
        Dictionary<string, object?>? suggestions = outcome switch
        {
            "partial" => new() { ["feedback_draft"] = "Incomplete draft", ["suggested_grade"] = 80 },
            "oversized-feedback" => new() { ["feedback_draft"] = new string('x', 10001) },
            "negative-grade" => new() { ["suggested_grade"] = -1 },
            "oversized-grade" => new() { ["suggested_grade"] = 101 },
            "fractional-grade" => new() { ["suggested_grade"] = 72.5 },
            "string-grade" => new() { ["suggested_grade"] = "72" },
            _ => null
        };
        using var handler = new AnalysisHandler((_, body, _) => Task.FromResult(outcome == "missing"
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : Reply(body, outcome, suggestions)));
        using var fixture = await CreateFixture(handler);
        await AttachZip(fixture);
        using var teacher = await fixture.TeacherAsync();
        var id = fixture.SubmissionAId;
        Assert.Equal(HttpStatusCode.Redirect, (await FormClient.PostAsync(teacher, $"/Assignments/AnalyzeSubmission/{id}",
            new(), $"/Assignments/Submission/{id}")).StatusCode);
        var html = await WaitForStatus(teacher, $"/Assignments/SubmissionAnalysisStatus/{id}", status);
        Assert.Contains(message, html);
        Assert.Contains("Run analysis again", html);
        Assert.DoesNotContain("data-analysis-prefill", html);
        var analysis = Assert.Single(await fixture.ReadAsync(db => db.AIAnalyses.ToListAsync()));
        Assert.Null(analysis.FeedbackDraft);
        Assert.Null(analysis.SuggestedGrade);
        var savedFindings = await fixture.ReadAsync(db => db.AIAnalysisFindings.CountAsync());
        Assert.Equal(outcome == "partial" ? 1 : 0, savedFindings);
    }

    [Fact]
    public async Task OwnershipRoleAntiforgeryAndZipAreCheckedBeforeQueueing()
    {
        using var handler = new AnalysisHandler((_, _, _) => throw new InvalidOperationException("Unexpected AI call."));
        using var fixture = await CreateFixture(handler);
        using var teacher = await fixture.TeacherAsync();
        using var other = await fixture.TeacherAsync(other: true);
        using var student = await fixture.StudentAsync();
        var id = fixture.SubmissionAId;
        var action = $"/Assignments/AnalyzeSubmission/{id}";
        var status = $"/Assignments/SubmissionAnalysisStatus/{id}";

        Assert.Equal(HttpStatusCode.BadRequest, (await FormClient.PostAsync(teacher, action, new(),
            $"/Assignments/Submission/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await FormClient.PostAsync(other, action, new(), "/Teacher")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(status)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await student.GetAsync(status)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await teacher.PostAsync(action, new FormUrlEncodedContent([]))).StatusCode);
        Assert.Empty(await fixture.ReadAsync(db => db.AIAnalyses.ToListAsync()));
    }

    private static Task<OwnershipFixture> CreateFixture(HttpMessageHandler handler) => OwnershipFixture.CreateAsync(app =>
        app.ConfigureServices = services => services.AddHttpClient<AIServiceClient>().ConfigurePrimaryHttpMessageHandler(() => handler));

    private static async Task AttachZip(OwnershipFixture fixture)
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddFile(zip, "project/main.cs", "class Program {}\r\n");
            AddFile(zip, "project/obj/generated.cs", "Generated");
            AddFile(zip, "project/image.png", "Unsupported");
        }
        content.Position = 0;
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SubmissionFileStore>();
        var saved = await store.SaveAsync(new FormFile(content, 0, content.Length, "Upload", "project.zip"));
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var submission = await db.Submissions.Include(s => s.Assignment).SingleAsync(s => s.Id == fixture.SubmissionAId);
        submission.Content = "private submission note";
        submission.StoredFileName = saved.StoredName;
        submission.OriginalFileName = saved.OriginalName;
        submission.FileSize = saved.Size;
        submission.Assignment.Description = "Explain a key";
        await db.SaveChangesAsync();
    }

    private static void AddFile(ZipArchive archive, string path, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(path).Open());
        writer.Write(text);
    }

    private static HttpResponseMessage Reply(string body, string outcome = "completed",
        Dictionary<string, object?>? suggestions = null)
    {
        using var request = JsonDocument.Parse(body);
        var root = request.RootElement;
        var response = JsonSerializer.SerializeToNode(new
            {
                contract_version = "1.0.0",
                request_id = root.GetProperty("request_id").GetString(),
                analysis_id = "test-analysis",
                submission_id = root.GetProperty("submission_id").GetInt32() + (outcome == "wrong-id" ? 1 : 0),
                status = outcome == "partial" ? "partial" : "completed",
                agent_runs = new[]
                {
                    new { agent_type = "requirement", status = "completed" },
                    new { agent_type = "code_review", status = "completed" },
                    new { agent_type = "security", status = outcome == "partial" ? "failed" : "completed" },
                    new { agent_type = "judge", status = outcome == "partial" ? "skipped" : "completed" },
                    new { agent_type = "feedback", status = outcome == "partial" ? "skipped" : "completed" }
                },
                requirement_results = Array.Empty<object>(),
                overall_summary = "Review the input handling.",
                metadata = new { model_versions = new[] { new { name = "qwen3:8b", digest = "sha256:test" } } },
                findings = new[]
                {
                    new
                    {
                        finding_id = "finding-1", agent_type = "requirement", category = "validation",
                        severity = "low", status = "needs_review", requirement_id = "assignment-instructions",
                        title = "Clarify input handling", description = "The method has no input.",
                        evidence = new[]
                        {
                            new
                            {
                                file_path = outcome == "unknown-evidence" ? "project/absent.cs" : "project/main.cs",
                                line_start = 1, line_end = 1, excerpt = "class Program {}"
                            }
                        },
                        suggestion = "Document the expected input.", contributing_agents = new[] { "requirement" }
                    }
                }
            })!.AsObject();
        if (suggestions != null)
            foreach (var (key, value) in suggestions)
                response[key] = JsonSerializer.SerializeToNode(value);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(response.ToJsonString(), System.Text.Encoding.UTF8, "application/json")
        };
    }

    private static async Task<string> WaitForStatus(HttpClient client, string route, string status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var marker = $"</strong> {status}";
        while (true)
        {
            var html = await client.GetStringAsync(route, timeout.Token);
            if (html.Contains(marker, StringComparison.Ordinal)) return html;
            await Task.Delay(100, timeout.Token);
        }
    }

    private sealed class AnalysisHandler(Func<string, string, CancellationToken, Task<HttpResponseMessage>> reply)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            await reply(request.RequestUri!.AbsolutePath, await request.Content!.ReadAsStringAsync(ct), ct);
    }
}

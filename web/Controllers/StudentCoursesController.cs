using System.Security.Claims;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Security;
using HomeworkPlatform.Web.Services;
using HomeworkPlatform.Web.Services.AI;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeworkPlatform.Web.Controllers;

[Authorize(Roles = AppRoles.Student)]
public class StudentCoursesController(
    ApplicationDbContext database,
    AIServiceClient ai,
    IOptions<AIServiceOptions> options,
    StudentPanelReader panel,
    TutorConversationService tutorHistory) : Controller
{
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    private IQueryable<Course> Enrolled => database.Courses.Where(c => c.IsActive &&
        database.StudentCourses.Any(e => e.CourseId == c.Id && e.StudentId == UserId));

    [HttpGet] public async Task<IActionResult> Index() => View(await panel.Courses(UserId));

    [HttpGet]
    public async Task<IActionResult> Details([FromRoute] int id, CancellationToken ct)
    {
        var course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (course == null) return NotFound();
        var card = (await panel.Courses(UserId)).SingleOrDefault(c => c.Course.Id == id);
        if (card == null) return NotFound();
        var materials = await database.CourseMaterials.AsNoTracking().Where(m => m.CourseId == id).OrderBy(m => m.OriginalFileName).ToListAsync(ct);
        ViewData["TutorTurnCount"] = await tutorHistory.GetTurnCountAsync(UserId, id, null, ct);
        return View(new HomeworkPlatform.Web.Models.StudentCourseDetailViewModel(card, materials, (await panel.Assignments(UserId)).Where(a => a.Assignment.CourseId == id).ToList()));
    }

    [HttpGet]
    public async Task<IActionResult> Tutor([FromRoute] int id, int? assignmentId = null, CancellationToken ct = default)
    {
        var course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (course == null) return NotFound();

        Assignment? assignment = null;
        if (assignmentId.HasValue)
        {
            assignment = await LoadAuthorizedAssignmentAsync(id, assignmentId.Value, ct);
            if (assignment == null) return NotFound();
            ViewData["AssignmentId"] = assignment.Id;
        }

        ViewData["CourseId"] = id;
        ViewData["CourseName"] = course.Name;
        var model = await tutorHistory.BuildConversationViewModelAsync(UserId, course, assignment, null, null, ct);
        return View("Tutor", model);
    }

    private Task<Assignment?> LoadAuthorizedAssignmentAsync(int courseId, int assignmentId, CancellationToken ct) =>
        database.Assignments.AsNoTracking().SingleOrDefaultAsync(a =>
            a.Id == assignmentId && a.CourseId == courseId && a.Course.IsActive
            && database.StudentCourses.Any(e => e.CourseId == a.CourseId && e.StudentId == UserId), ct);

    private IActionResult AIUnavailable(int courseId, string message, int status = 502)
    {
        Response.StatusCode = status;
        ViewData["AIMessage"] = message;
        return View("AIUnavailable", courseId);
    }

    public record SourceRequest(string Question, int CourseId, int TopK);
    public record SourceMetadata(int CourseId, int MaterialId, int PageNumber, string ChunkId);
    public record SourceHit(string Text, double Score, SourceMetadata? Metadata);
    public record SourceResponse(int CourseId, List<SourceHit>? Results);
    public record CourseSource(string FileName, int PageNumber, string Text)
    {
        public int MaterialId { get; init; }
        public int? SharedMaterialId { get; init; }
        public int? OriginCourseId { get; init; }
        public string ChunkId { get; init; } = "";
        public double Similarity { get; init; }
        public string SourceType { get; init; } = "course";
        public string? Url { get; init; }
        public DateTimeOffset? RetrievedAt { get; init; }
        public string? OriginCourseName { get; init; }
    }
    public record SharedMaterialAccess(int Id, int CourseId, string CourseName, string FileName);
    public record SharedSourceRequest(string Question, int CourseId, string EducationLevel, int GradeLevel, List<int> MaterialIds, int TopK);
    public record WebSearchRequest(string Query);
    public record WebSearchHit(string SourceType, string Title, string Url, string Text, double Score, DateTimeOffset RetrievedAt);
    public record WebSearchResponse(List<WebSearchHit>? Results);
    public record TutorSource(string SourceId, string Text, string SourceType, string? Title, string? Url);
    public record TutorContext(int CourseId, string EducationLevel, int GradeLevel);
    public record TutorAssignmentContext(int AssignmentId, string Title, string Description);
    public record TutorRequest(
        string Question,
        TutorContext Context,
        List<TutorSource> Sources,
        TutorAssignmentContext? Assignment,
        List<TutorHistoryTurn> History);
    public record TutorResponse(string Status, string Explanation, string NextStep, List<string>? Citations);

    [HttpPost]
    public async Task<IActionResult> SearchSources(
        [FromRoute] int id,
        string? question,
        CancellationToken ct,
        bool tutor = false,
        int? assignmentId = null,
        string? submissionId = null)
    {
        var course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (course == null) return NotFound();
        ViewData["CourseId"] = id;
        ViewData["CourseName"] = course.Name;
        question = question?.Trim();
        if (string.IsNullOrEmpty(question) || question.Length > 4000)
            return AIUnavailable(id, "Enter a question between 1 and 4000 characters.", 400);

        ViewData["Question"] = question;
        Assignment? assignment = null;
        if (assignmentId.HasValue)
        {
            assignment = await LoadAuthorizedAssignmentAsync(id, assignmentId.Value, ct);
            if (assignment == null) return NotFound();
            ViewData["AssignmentId"] = assignment.Id;
        }

        string effectiveSubmissionId = "";
        int expectedSequence = 1;
        string? previousStudentQuestion = null;
        List<TutorHistoryTurn> history = [];

        if (tutor)
        {
            var clientSubmissionId = submissionId?.Trim();
            if (!string.IsNullOrEmpty(clientSubmissionId))
            {
                if (clientSubmissionId.Length > 64)
                    return AIUnavailable(id, "Invalid submission identifier.", 400);
                if (await tutorHistory.HasSubmissionAsync(UserId, id, assignment?.Id, clientSubmissionId, ct))
                    return RedirectToAction(nameof(Tutor), new { id, assignmentId = assignment?.Id });
                effectiveSubmissionId = clientSubmissionId;
            }
            else
            {
                effectiveSubmissionId = Guid.NewGuid().ToString("N");
            }

            var existingTurns = await tutorHistory.GetTurnsAsync(UserId, id, assignment?.Id, ct);
            expectedSequence = (existingTurns.LastOrDefault()?.Sequence ?? 0) + 1;
            previousStudentQuestion = existingTurns.LastOrDefault()?.Question;
            history = TutorConversationService.BuildHistory(existingTurns);
        }

        var readyCount = await database.CourseMaterials.CountAsync(m => m.CourseId == id && m.Status == MaterialStatus.Ready, ct);
        ViewData["ReadyMaterialCount"] = readyCount;
        if (!tutor && readyCount == 0)
        {
            if (!await Enrolled.AnyAsync(c => c.Id == id, ct)) return NotFound();
            return View("SearchSources", new List<CourseSource>());
        }

        var baseRetrievalQuestion = TutorConversationService.BuildBaseRetrievalQuestion(question, assignment);
        var materialRetrievalQuestion = tutor
            ? TutorConversationService.BuildMaterialRetrievalQuestion(question, assignment, previousStudentQuestion)
            : baseRetrievalQuestion;

        var sources = new List<CourseSource>();
        if (readyCount > 0)
        {
            var response = await ai.PostJsonAsync<SourceRequest, SourceResponse>("rag/retrieve", new(materialRetrievalQuestion, id, 20), ct);
            if (!response.Success || response.Data?.CourseId != id || response.Data.Results is null)
                return AIUnavailable(id, "Course sources could not be searched right now. Check that the AI service is running and try again.");

            var hits = response.Data.Results
                .Where(hit => hit?.Metadata is { CourseId: var courseId, MaterialId: > 0, PageNumber: > 0 } && courseId == id
                    && !string.IsNullOrWhiteSpace(hit.Metadata.ChunkId)
                    && double.IsFinite(hit.Score) && hit.Score >= options.Value.SourceMinimumScore && hit.Score <= 1.000001
                    && !string.IsNullOrWhiteSpace(hit.Text))
                .OrderByDescending(hit => hit.Score)
                .DistinctBy(hit => (hit.Metadata!.MaterialId, hit.Metadata.ChunkId)).ToList();
            var ids = hits.Select(hit => hit.Metadata!.MaterialId).Distinct().ToArray();
            var allowed = await database.CourseMaterials.AsNoTracking()
                .Where(m => m.CourseId == id && m.Status == MaterialStatus.Ready && ids.Contains(m.Id)
                    && Enrolled.Any(c => c.Id == m.CourseId))
                .ToDictionaryAsync(m => m.Id, m => m.OriginalFileName, ct);
            sources = hits.Where(hit => allowed.ContainsKey(hit.Metadata!.MaterialId)).Take(3)
                .Select(hit => new CourseSource(allowed[hit.Metadata!.MaterialId], hit.Metadata.PageNumber, hit.Text)
                { MaterialId = hit.Metadata.MaterialId, ChunkId = hit.Metadata.ChunkId, Similarity = hit.Score }).ToList();
        }
        if (tutor && sources.Count == 0 && course.AllowSharedMaterialSearch)
        {
            var candidateIds = await database.CourseMaterials.AsNoTracking()
                .Where(m => m.IsShared && m.Status == MaterialStatus.Ready && m.Course.IsActive
                    && m.CourseId != id && m.Course.EducationLevel == course.EducationLevel
                    && m.Course.GradeLevel == course.GradeLevel)
                .OrderByDescending(m => m.Id).Select(m => m.Id).Take(100).ToListAsync(ct);
            if (candidateIds.Count > 0)
            {
                var shared = await ai.PostJsonAsync<SharedSourceRequest, SourceResponse>(
                    "rag/retrieve-shared",
                    new(materialRetrievalQuestion, id, course.EducationLevel.ToString(), course.GradeLevel, candidateIds, 20), ct);
                if (!shared.Success || shared.Data?.CourseId != id || shared.Data.Results is null)
                    return AIUnavailable(id, "Shared course sources could not be searched right now. Please try again later.");

                var allowedShared = await database.CourseMaterials.AsNoTracking()
                    .Where(m => candidateIds.Contains(m.Id) && m.IsShared && m.Status == MaterialStatus.Ready
                        && m.Course.IsActive && m.CourseId != id
                        && m.Course.EducationLevel == course.EducationLevel && m.Course.GradeLevel == course.GradeLevel)
                    .Select(m => new SharedMaterialAccess(m.Id, m.CourseId, m.Course.Name, m.OriginalFileName))
                    .ToDictionaryAsync(m => m.Id, ct);
                sources = shared.Data.Results
                    .Where(hit => hit?.Metadata is { MaterialId: > 0, PageNumber: > 0 }
                        && allowedShared.TryGetValue(hit.Metadata.MaterialId, out var access)
                        && hit.Metadata.CourseId == access.CourseId
                        && !string.IsNullOrWhiteSpace(hit.Metadata.ChunkId)
                        && double.IsFinite(hit.Score) && hit.Score >= options.Value.SourceMinimumScore && hit.Score <= 1.000001
                        && !string.IsNullOrWhiteSpace(hit.Text))
                    .OrderByDescending(hit => hit.Score)
                    .DistinctBy(hit => (hit.Metadata!.MaterialId, hit.Metadata.ChunkId)).Take(3)
                    .Select(hit =>
                    {
                        var access = allowedShared[hit.Metadata!.MaterialId];
                        return new CourseSource(access.FileName, hit.Metadata.PageNumber, hit.Text)
                        {
                            SharedMaterialId = access.Id,
                            OriginCourseId = access.CourseId,
                            ChunkId = hit.Metadata.ChunkId,
                            Similarity = hit.Score,
                            SourceType = "shared",
                            OriginCourseName = access.CourseName
                        };
                    }).ToList();
            }
        }
        if (tutor && sources.Count == 0 && course.AllowWebSearch)
        {
            var web = await ai.PostJsonAsync<WebSearchRequest, WebSearchResponse>(
                "web/search", new(baseRetrievalQuestion), ct);
            if (!web.Success || web.Data?.Results is null)
                return AIUnavailable(id, "Web sources could not be searched right now. Please try again later.");
            sources = web.Data.Results
                .Where(hit => hit.SourceType == "web"
                    && !string.IsNullOrWhiteSpace(hit.Title) && hit.Title.Length <= 300
                    && !string.IsNullOrWhiteSpace(hit.Text) && hit.Text.Length <= 2000
                    && TutorConversationService.IsSafeWebUrl(hit.Url)
                    && double.IsFinite(hit.Score) && hit.Score >= 0 && hit.Score <= 1)
                .OrderByDescending(hit => hit.Score).Take(3)
                .Select((hit, index) => new CourseSource(hit.Title, 0, hit.Text)
                {
                    ChunkId = $"web-{index + 1}",
                    Similarity = hit.Score,
                    SourceType = "web",
                    Url = hit.Url,
                    RetrievedAt = hit.RetrievedAt
                }).ToList();
        }
        if (!await Enrolled.AnyAsync(c => c.Id == id, ct)) return NotFound();
        ViewData["CourseId"] = id;
        if (!tutor) return View(sources);

        course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (course == null) return NotFound();
        if (assignment != null)
        {
            assignment = await LoadAuthorizedAssignmentAsync(id, assignment.Id, ct);
            if (assignment == null) return NotFound();
        }

        var tutorSources = sources.Select((source, index) => new TutorSource(
            $"s{index + 1}", source.Text, source.SourceType,
            source.SourceType is "web" or "shared" ? source.FileName : null, source.Url)).ToList();
        var tutorAssignment = assignment == null ? null : new TutorAssignmentContext(
            assignment.Id,
            assignment.Title,
            assignment.Description.Length > 4000 ? assignment.Description[..4000] : assignment.Description);
        var reply = await ai.PostJsonAsync<TutorRequest, TutorResponse>("tutor/answer",
            new(question, new(id, course.EducationLevel.ToString(), course.GradeLevel), tutorSources, tutorAssignment, history), ct);

        course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (course == null) return NotFound();
        if (assignment != null)
        {
            assignment = await LoadAuthorizedAssignmentAsync(id, assignment.Id, ct);
            if (assignment == null) return NotFound();
        }

        var explanation = reply.Data?.Explanation?.Trim();
        var nextStep = reply.Data?.NextStep?.Trim();
        if (!reply.Success || reply.Data == null
            || string.IsNullOrEmpty(explanation) || explanation.Length > 6000
            || string.IsNullOrEmpty(nextStep) || nextStep.Length > 1000
            || reply.Data.Status is not ("answered" or "no_source" or "guidance_only")
            || reply.Data.Citations == null
            || (reply.Data.Status == "answered" && reply.Data.Citations.Count == 0)
            || reply.Data.Citations.Any(key => !tutorSources.Any(source => source.SourceId == key)))
            return AIUnavailable(id, "The AI Tutor could not prepare a reply. Please try again later.");

        var storedCitations = new List<TutorStoredCitation>();
        foreach (var key in reply.Data.Citations.Distinct())
        {
            var sourceIndex = int.TryParse(key.TrimStart('s'), out var number) ? number - 1 : -1;
            if (sourceIndex < 0 || sourceIndex >= sources.Count) continue;
            var cited = sources[sourceIndex];
            storedCitations.Add(cited.SourceType switch
            {
                "course" => new TutorStoredCitation("course", cited.MaterialId, null, cited.PageNumber, null, null, null),
                "shared" => new TutorStoredCitation("shared", cited.SharedMaterialId, cited.OriginCourseId, cited.PageNumber, null, null, null),
                "web" => new TutorStoredCitation("web", null, null, null, cited.FileName, cited.Url, cited.RetrievedAt),
                _ => throw new InvalidOperationException("Unsupported source type.")
            });
        }

        var turn = new TutorTurn
        {
            StudentId = UserId,
            CourseId = id,
            AssignmentId = assignment?.Id,
            Sequence = expectedSequence,
            SubmissionId = effectiveSubmissionId,
            Question = question,
            Explanation = explanation,
            NextStep = nextStep,
            Status = reply.Data.Status,
            CitationsJson = TutorConversationService.SerializeCitations(storedCitations),
            CreatedAtUtc = DateTime.UtcNow
        };

        var outcome = await tutorHistory.TrySaveTurnAsync(turn, ct);
        if (outcome is TutorTurnSaveOutcome.Saved or TutorTurnSaveOutcome.DuplicateSubmission)
            return RedirectToAction(nameof(Tutor), new { id, assignmentId = assignment?.Id });

        Response.StatusCode = StatusCodes.Status409Conflict;
        var updatedModel = await tutorHistory.BuildConversationViewModelAsync(
            UserId,
            course,
            assignment,
            "Your conversation was updated by another request. Review the latest messages below and submit your question again.",
            question,
            ct);
        return View("Tutor", updatedModel);
    }
}

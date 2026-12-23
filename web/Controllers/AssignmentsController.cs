using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Models.Work;
using HomeworkPlatform.Web.Security;
using HomeworkPlatform.Web.Services.AI;
using HomeworkPlatform.Web.Services.Files;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
namespace HomeworkPlatform.Web.Controllers;

[Authorize(Roles = AppRoles.Teacher)]
[RequestSizeLimit(SubmissionFileOptions.RequestSizeLimit)]
[RequestFormLimits(MultipartBodyLengthLimit = SubmissionFileOptions.RequestSizeLimit)]
public class AssignmentsController(ApplicationDbContext database, AssignmentFileStore files, AIServiceClient ai,
    HomeworkPlatform.Web.Services.NotificationCenter notifications, ILogger<AssignmentsController> logger, IDataProtectionProvider dataProtection) : Controller
{
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    private IQueryable<Assignment> Owned => database.Assignments.Include(a => a.Course).Include(a => a.Requirements)
        .Include(a => a.RubricCriteria).Include(a => a.Attachments).AsSplitQuery().Where(a => a.Course.TeacherId == UserId);
    private readonly ITimeLimitedDataProtector draftProtector = dataProtection
        .CreateProtector("HomeworkPlatform.AssignmentDraft.v1").ToTimeLimitedDataProtector();
    private Task<bool> OwnsCourse(int courseId) => database.Courses.AnyAsync(c => c.Id == courseId && c.TeacherId == UserId);

    private static void ApplyForm(Assignment assignment, AssignmentForm model)
    {
        assignment.Title = model.Title.Trim(); assignment.Description = model.Description ?? "";
        assignment.DueDate = model.DueDate;
    }
    // Rows are updated in place. Grades already given keep their own copy of the criteria.
    private static void ApplyRubric(Assignment assignment, AssignmentForm model)
    {
        if (!model.RubricEdited) return;
        var saved = assignment.RubricCriteria.OrderBy(r => r.Order).ToList();
        foreach (var extra in saved.Skip(model.Rubric.Count)) assignment.RubricCriteria.Remove(extra);
        for (var i = 0; i < model.Rubric.Count; i++)
        {
            var row = i < saved.Count ? saved[i] : new AssignmentRubricCriterion { Order = saved.Count == 0 ? i + 1 : saved[^1].Order + i - saved.Count + 1 };
            if (i >= saved.Count) assignment.RubricCriteria.Add(row);
            row.Criterion = model.Rubric[i].Criterion.Trim();
            row.Description = model.Rubric[i].Description?.Trim() ?? "";
            row.Points = model.Rubric[i].Points!.Value;
        }
    }
    private void ValidateRubric(AssignmentForm model)
    {
        if (model.Rubric.GroupBy(row => row.Criterion?.Trim(), StringComparer.OrdinalIgnoreCase).Any(group => !string.IsNullOrEmpty(group.Key) && group.Count() > 1))
            ModelState.AddModelError(nameof(model.Rubric), "Give each rubric criterion a different name.");
        // A missing or out-of-range value already has its own message.
        int?[] points = model.Draft is { } draft ? draft.Rubric.Select(row => (int?)row.Points).ToArray() : model.Rubric.Select(row => row.Points).ToArray();
        if (points.Length > 0 && points.All(value => value is >= 1 and <= 100) && points.Sum() is { } total && total != RubricScore.RequiredTotal)
            ModelState.AddModelError(nameof(model.Rubric), $"The rubric must total {RubricScore.RequiredTotal} points. It now totals {total}: "
                + (total < RubricScore.RequiredTotal ? $"add {RubricScore.RequiredTotal - total} more." : $"remove {total - RubricScore.RequiredTotal}."));
    }
    private async Task<bool> AddFiles(Assignment assignment, AssignmentForm model)
    {
        if (model.Attachments.Count > 5 || assignment.Attachments.Count + model.Attachments.Count > 5)
            ModelState.AddModelError(nameof(model.Attachments), "An assignment can have up to 5 attachments.");
        if (model.Attachments.Sum(f => (decimal)f.Length) > 20 * 1024 * 1024)
            ModelState.AddModelError(nameof(model.Attachments), "New attachments must total 20 MB or less.");
        if (!ModelState.IsValid) return false;
        var saved = new List<AssignmentAttachment>();
        try
        {
            foreach (var upload in model.Attachments)
            {
                var file = await files.SaveAsync(upload, HttpContext.RequestAborted);
                saved.Add(new AssignmentAttachment { StoredFileName = file.StoredName, OriginalFileName = file.OriginalName, FileSize = file.Size });
            }
            assignment.Attachments.AddRange(saved);
            return true;
        }
        catch (Exception exception) when (exception is SubmissionFileException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            foreach (var file in saved) files.DeleteIfPresent(file.StoredFileName);
            if (exception is OperationCanceledException) throw;
            logger.LogWarning(exception, "Assignment attachments could not be stored.");
            ModelState.AddModelError(nameof(model.Attachments), "The attachment could not be saved. Use a valid PDF, DOCX, PPTX or UTF-8 TXT file (up to 20 MB total).");
            return false;
        }
    }

    [HttpPost] public async Task<IActionResult> RemoveAttachment(int id)
    {
        var attachment = await database.AssignmentAttachments.Include(a => a.Assignment)
            .SingleOrDefaultAsync(a => a.Id == id && a.Assignment.Course.TeacherId == UserId);
        if (attachment == null) return NotFound();
        database.AssignmentAttachments.Remove(attachment);
        await database.SaveChangesAsync();
        files.DeleteIfPresent(attachment.StoredFileName);
        return RedirectToAction(nameof(Edit), new { id = attachment.AssignmentId });
    }

    [HttpGet] public async Task<IActionResult> Index([FromQuery] int? courseId)
    {
        if (courseId.HasValue && !await OwnsCourse(courseId.Value)) return NotFound();
        var query = Owned.AsNoTracking();
        if (courseId.HasValue) query = query.Where(a => a.CourseId == courseId.Value);
        ViewData["SubmissionCounts"] = await database.Submissions.Where(s => s.Assignment.Course.TeacherId == UserId)
            .GroupBy(s => s.AssignmentId).ToDictionaryAsync(g => g.Key, g => g.Count());
        return View(await query.OrderBy(a => a.Title).ToListAsync());
    }
    [HttpGet] public async Task<IActionResult> Details([FromRoute] int id)
    {
        var assignment = await Owned.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id);
        return assignment == null ? NotFound() : View(assignment);
    }
    [HttpGet] public async Task<IActionResult> Create([FromQuery] int courseId)
    {
        var course = await LoadCreateCourse(courseId);
        if (course == null) return NotFound();
        return View(new AssignmentForm());
    }

    public record AgentContext(int CourseId, string EducationLevel, int GradeLevel);
    public record DraftRequest(string Topic, AgentContext Context, string Difficulty);
    public record DraftResponse(string Status, string? Title, string? Description, string? Difficulty,
        List<string>? LearningObjectives, List<AssignmentRequirementForm>? Requirements, List<AssignmentRubricForm>? Rubric);
    private record DraftIdentity(Guid Id, int CourseId, string TeacherId);
    public record ReviewRequirement(string Title, string Description, int Weight);
    public record ReviewCriterion(string Criterion, string Description, int Points);
    public record ReviewRequest(string Title, string Description, AgentContext Context, string LearningObjectives,
        ReviewRequirement[] Requirements, ReviewCriterion[] Rubric, int AttachmentCount);
    public record ReviewCourseEvidence(string SourceId, int MaterialId, int PageNumber, string Quote);
    public record ReviewFinding(string Issue, string AssignmentSection, string AssignmentQuote, ReviewCourseEvidence? Course);
    public record ReviewResponse(string Status, string Summary, List<string>? Findings, List<string>? SourceIds,
        List<ReviewFinding>? FindingEvidence);

    [HttpPost]
    public async Task<IActionResult> Draft([FromQuery] int courseId, [FromForm] string? topic,
        [FromForm] Difficulty draftDifficulty, CancellationToken cancellationToken)
    {
        var course = await LoadCreateCourse(courseId, cancellationToken);
        if (course == null) return NotFound();
        topic = topic?.Trim() ?? "";
        ViewData["DraftTopic"] = topic;
        ViewData["DraftDifficulty"] = draftDifficulty;
        if (topic.Length is < 1 or > 500)
            ModelState.AddModelError("Topic", "Enter a topic of up to 500 characters.");
        if (!Enum.IsDefined(draftDifficulty))
            ModelState.AddModelError(nameof(draftDifficulty), "Select a valid difficulty.");
        if (!ModelState.IsValid)
            return View("Create", new AssignmentForm());
        var result = await ai.PostJsonAsync<DraftRequest, DraftResponse>("assignments/draft",
            new(topic, new(course.Id, course.EducationLevel.ToString(), course.GradeLevel),
                draftDifficulty.ToString()), cancellationToken);
        if (!result.Success || result.Data == null || result.Data.Status is not ("drafted" or "no_source"))
        {
            ModelState.AddModelError("", "The assignment agent could not draft from the course materials. Check that the AI service is running and try again.");
            return View("Create", new AssignmentForm());
        }
        if (result.Data.Status == "no_source")
        {
            ModelState.AddModelError("", "No ready course material matched this topic. Upload and process materials, then try again.");
            return View("Create", new AssignmentForm { });
        }
        var draft = new AssignmentDraftForm
        {
            Difficulty = draftDifficulty,
            LearningObjectives = result.Data.LearningObjectives == null ? null : string.Join('\n', result.Data.LearningObjectives),
            Requirements = result.Data.Requirements ?? [],
            Rubric = result.Data.Rubric ?? []
        };
        var form = new AssignmentForm
        {
            Title = result.Data.Title?.Trim() ?? "",
            Description = result.Data.Description?.Trim(),
            Draft = draft
        };
        if (result.Data.Difficulty != draftDifficulty.ToString() || form.Title.Length is < 1 or > 200
            || !HasText(form.Description, 10000) || result.Data.LearningObjectives is not { Count: >= 1 and <= 8 }
            || result.Data.LearningObjectives.Any(line => !HasText(line, 300) || line.Contains('\r') || line.Contains('\n'))
            || !HasDraftContent(draft))
        {
            ModelState.AddModelError("", "The assignment agent returned an incomplete draft.");
            return View("Create", new AssignmentForm());
        }
        draft.Token = draftProtector.Protect(
            JsonSerializer.Serialize(new DraftIdentity(Guid.NewGuid(), course.Id, UserId)), TimeSpan.FromHours(2));
        ViewData["DraftNotice"] = "Review the draft, set a due date, then publish it.";
        return View("Create", form);
    }

    private async Task<Course?> LoadCreateCourse(int courseId, CancellationToken cancellationToken = default)
    {
        var course = await database.Courses.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == courseId && c.TeacherId == UserId, cancellationToken);
        ViewData["DraftCourse"] = course;
        ViewData["CourseId"] = course?.Id;
        return course;
    }

    private static bool HasText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength;

    private static string[] ObjectiveLines(string? value) =>
        (value ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool HasDraftContent(AssignmentDraftForm form) =>
        form.Difficulty is { } difficulty && Enum.IsDefined(difficulty)
        && ObjectiveLines(form.LearningObjectives) is { Length: >= 1 and <= 8 } lines
        && lines.All(line => HasText(line, 300))
        && form.Requirements.Count is >= 1 and <= 8
        && form.Requirements.All(row => row != null && HasText(row.Title, 200)
            && HasText(row.Description, 1000) && row.Weight is >= 1 and <= 100)
        && form.Rubric.Count is >= 1 and <= 8
        && form.Rubric.All(row => row != null && HasText(row.Criterion, 200)
            && HasText(row.Description, 1000) && row.Points is >= 1 and <= 100);

    private DraftIdentity? ReadDraft(string token, int courseId)
    {
        try
        {
            var draft = JsonSerializer.Deserialize<DraftIdentity>(draftProtector.Unprotect(token));
            return draft != null && draft.CourseId == courseId && draft.TeacherId == UserId ? draft : null;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
        }
    }

    private Task<int?> FindPublishedDraft(Guid draftId, int courseId) =>
        database.Assignments.Where(a => a.AIDraftId == draftId && a.CourseId == courseId
            && a.Course.TeacherId == UserId).Select(a => (int?)a.Id).SingleOrDefaultAsync();

    [HttpPost]
    public async Task<IActionResult> Check([FromRoute] int id, CancellationToken cancellationToken)
    {
        var assignment = await Owned.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (assignment == null) return NotFound();
        if (string.IsNullOrWhiteSpace(assignment.Title) || (string.IsNullOrWhiteSpace(assignment.Description)
            && !assignment.Requirements.Any(r => !string.IsNullOrWhiteSpace(r.Title) || !string.IsNullOrWhiteSpace(r.Description))))
        {
            ViewData["ReviewError"] = "Add a title and requirements before testing this assignment.";
            return View("Details", assignment);
        }
        var result = await ai.PostJsonAsync<ReviewRequest, ReviewResponse>("assignments/review",
            new(assignment.Title, assignment.Description,
                new(assignment.CourseId, assignment.Course.EducationLevel.ToString(), assignment.Course.GradeLevel),
                assignment.LearningObjectives,
                assignment.Requirements.OrderBy(r => r.Order).ThenBy(r => r.Id)
                    .Select(r => new ReviewRequirement(r.Title, r.Description, r.Weight)).ToArray(),
                assignment.RubricCriteria.OrderBy(r => r.Order).ThenBy(r => r.Id)
                    .Select(r => new ReviewCriterion(r.Criterion, r.Description, r.Points)).ToArray(),
                assignment.Attachments.Count), cancellationToken);
        if (!result.Success || result.Data == null || result.Data.Status is not ("ready" or "revise" or "no_source")
            || string.IsNullOrWhiteSpace(result.Data.Summary))
            ViewData["ReviewError"] = "The test agent could not check this assignment. Check that the AI service is running and try again.";
        else
            ViewData["Review"] = result.Data;
        return View("Details", assignment);
    }

    [HttpPost] public async Task<IActionResult> Create([FromQuery] int courseId, AssignmentForm model)
    {
        if (await LoadCreateCourse(courseId) == null) return NotFound();
        DraftIdentity? draft = null;
        if (model.Draft is { } draftForm)
        {
            draft = string.IsNullOrEmpty(draftForm.Token) ? null : ReadDraft(draftForm.Token, courseId);
            if (draft == null)
                ModelState.AddModelError("", "This draft has expired or belongs to another course. Generate a new draft.");
            else if (await FindPublishedDraft(draft.Id, courseId) is int publishedId)
                return RedirectToAction(nameof(Details), new { id = publishedId });
            if (!HasText(model.Description, 10000) || !HasDraftContent(draftForm))
                ModelState.AddModelError("", "Complete the description, difficulty, learning objectives, requirements and rubric before publishing.");
        }
        ValidateRubric(model);
        if (!ModelState.IsValid) return View(model);
        var assignment = new Assignment { CourseId = courseId, Title = model.Title.Trim(), Description = model.Description ?? "" };
        ApplyForm(assignment, model);
        if (!await AddFiles(assignment, model)) return View(model);
        if (draft != null && model.Draft is { } publish)
        {
            assignment.AIDraftId = draft.Id;
            assignment.CreatedByAI = true;
            assignment.Difficulty = publish.Difficulty!.Value;
            assignment.LearningObjectives = string.Join('\n', ObjectiveLines(publish.LearningObjectives));
            assignment.Requirements = publish.Requirements.Select((row, index) => new AssignmentRequirement
            {
                Title = row.Title.Trim(), Description = row.Description.Trim(), Weight = row.Weight, Order = index + 1
            }).ToList();
            assignment.RubricCriteria = publish.Rubric.Select((row, index) => new AssignmentRubricCriterion
            {
                Criterion = row.Criterion.Trim(), Description = row.Description.Trim(), Points = row.Points, Order = index + 1
            }).ToList();
        }
        else ApplyRubric(assignment, model);
        database.Assignments.Add(assignment);
        await notifications.AddNewAssignmentAsync(assignment);
        try { await database.SaveChangesAsync(); }
        catch (DbUpdateException exception)
        {
            foreach (var attachment in assignment.Attachments) files.DeleteIfPresent(attachment.StoredFileName);
            if (draft != null && await FindPublishedDraft(draft.Id, courseId) is int publishedId)
                return RedirectToAction(nameof(Details), new { id = publishedId });
            logger.LogError(exception, "Assignment could not be saved.");
            ModelState.AddModelError("", "The assignment could not be saved. Please try again.");
            return View(model);
        }
        return RedirectToAction(nameof(Details), new { id = assignment.Id });
    }
    [HttpGet] public async Task<IActionResult> Edit([FromRoute] int id)
    {
        var assignment = await Owned.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id);
        return assignment == null ? NotFound() : View(new AssignmentForm { Title = assignment.Title, Description = assignment.Description, DueDate = assignment.DueDate, ExistingAttachments = assignment.Attachments,
            Rubric = assignment.RubricCriteria.OrderBy(r => r.Order).Select(r => new RubricRowForm { Criterion = r.Criterion, Description = r.Description, Points = r.Points }).ToList() });
    }
    [HttpPost] public async Task<IActionResult> Edit([FromRoute] int id, AssignmentForm model)
    {
        var assignment = await Owned.SingleOrDefaultAsync(a => a.Id == id);
        if (assignment == null) return NotFound();
        model.ExistingAttachments = assignment.Attachments.ToList();
        ValidateRubric(model);
        if (!ModelState.IsValid) return View(model);
        if (!await AddFiles(assignment, model)) return View(model);
        ApplyForm(assignment, model);
        ApplyRubric(assignment, model);
        try { await database.SaveChangesAsync(); }
        catch (DbUpdateException exception)
        {
            foreach (var attachment in assignment.Attachments.Except(model.ExistingAttachments)) files.DeleteIfPresent(attachment.StoredFileName);
            logger.LogError(exception, "Assignment changes could not be saved.");
            ModelState.AddModelError("", "Changes could not be saved. Please try again.");
            return View(model);
        }
        return RedirectToAction(nameof(Details), new { id });
    }
    [HttpGet] public async Task<IActionResult> Delete([FromRoute] int id)
    {
        var assignment = await Owned.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id);
        return assignment == null ? NotFound() : View(assignment);
    }
    private IActionResult DeleteWarning(Assignment assignment, string message)
    {
        Response.StatusCode = StatusCodes.Status409Conflict;
        ViewData["DeleteWarning"] = message;
        return View("Delete", assignment);
    }
    [HttpPost, ActionName("Delete")] public async Task<IActionResult> DeleteConfirmed([FromRoute] int id)
    {
        var assignment = await Owned.SingleOrDefaultAsync(a => a.Id == id);
        if (assignment == null) return NotFound();
        if (await database.Submissions.AnyAsync(s => s.AssignmentId == id)) return DeleteWarning(assignment, "Bu ödev için öğrenci teslimi bulunduğundan ödev silinemez.");
        if (await database.SubmissionVersions.AnyAsync(v => v.AssignmentId == id)) return DeleteWarning(assignment, "Bu ödev için notlandırılmış eski teslimler bulunduğundan ödev silinemez.");
        database.Assignments.Remove(assignment);
        try { await database.SaveChangesAsync(); }
        catch (DbUpdateException) { return DeleteWarning(assignment, "Bu ödeve bağlı kayıtlar bulunduğundan ödev silinemedi."); }
        foreach (var attachment in assignment.Attachments) files.DeleteIfPresent(attachment.StoredFileName);
        return RedirectToAction(nameof(Index), new { courseId = assignment.CourseId });
    }
    [HttpGet] public async Task<IActionResult> Submissions([FromRoute] int id)
    {
        if (!await Owned.AnyAsync(a => a.Id == id)) return NotFound();
        var submissions = await database.Submissions.AsNoTracking()
            .Where(s => s.AssignmentId == id).OrderBy(s => s.CreatedAt).ToListAsync();
        var studentIds = submissions.Select(s => s.StudentId).Distinct().ToList();
        ViewData["StudentEmails"] = await database.Users.AsNoTracking()
            .Where(u => studentIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Email ?? u.UserName ?? "Bilinmeyen öğrenci");
        return View(submissions);
    }
    [HttpPost] public async Task<IActionResult> Review([FromRoute] int id, ReviewForm model)
    {
        var submission = await database.Submissions.Include(s => s.Assignment).ThenInclude(a => a.RubricCriteria)
            .SingleOrDefaultAsync(s => s.Id == id && s.Assignment.Course.TeacherId == UserId);
        if (submission == null) return NotFound();
        var rubric = submission.Assignment.RubricCriteria.OrderBy(r => r.Order).ToList();
        if (rubric.Count > 0)
        {
            ModelState.Remove(nameof(model.Grade));
            foreach (var row in rubric.Where(row => model.Scores.GetValueOrDefault(row.Id) is not { } points || points < 0 || points > row.Points))
                ModelState.AddModelError($"Scores[{row.Id}]", $"{row.Criterion}: enter points from 0 to {row.Points}.");
        }
        if (!ModelState.IsValid) return await SubmissionView(submission);
        submission.RubricScores = rubric.Select(row => new RubricScore(row.Criterion, model.Scores[row.Id]!.Value, row.Points)).ToList();
        submission.TeacherFeedback = model.Feedback.Trim();
        submission.TeacherGrade = rubric.Count > 0 ? RubricScore.Grade(submission.RubricScores) : model.Grade;
        submission.ReviewedAt = DateTime.UtcNow;
        await notifications.AddGradedAsync(submission);
        await database.SaveChangesAsync();
        return RedirectToAction(nameof(Submission), new { id });
    }
    private async Task LoadStudentEmail(string studentId)
    {
        ViewData["StudentEmail"] = await database.Users.AsNoTracking()
            .Where(u => u.Id == studentId).Select(u => u.Email ?? u.UserName).SingleOrDefaultAsync();
    }
    [HttpGet] public async Task<IActionResult> Submission([FromRoute] int id)
    {
        var submission = await database.Submissions.AsNoTracking().Include(s => s.Assignment).ThenInclude(a => a.RubricCriteria)
            .SingleOrDefaultAsync(s => s.Id == id && s.Assignment.Course.TeacherId == UserId);
        return submission == null ? NotFound() : await SubmissionView(submission);
    }
    private async Task<IActionResult> SubmissionView(Submission submission)
    {
        await LoadStudentEmail(submission.StudentId);
        ViewData["AnalysisPanel"] = await GetAnalysisPanelAsync(submission, HttpContext.RequestAborted);
        ViewData["Versions"] = await database.SubmissionVersions.AsNoTracking()
            .Where(v => v.AssignmentId == submission.AssignmentId && v.StudentId == submission.StudentId)
            .OrderBy(v => v.ReviewedAt).ToListAsync();
        return View("Submission", submission);
    }

    [HttpPost]
    public async Task<IActionResult> AnalyzeSubmission([FromRoute] int id, [FromForm] bool renderPanel, CancellationToken ct)
    {
        var submission = await GetOwnedSubmissionAsync(id, ct);
        if (submission == null) return NotFound();
        if (!SubmissionAnalysisArchive.HasZip(submission)) return BadRequest("Upload a ZIP submission to run analysis.");

        var panel = await GetAnalysisPanelAsync(submission, ct);
        if (!panel.IsActive)
        {
            database.AIAnalyses.Add(new AIAnalysis { SubmissionId = id, SubmissionVersion = submission.UpdatedAt });
            try
            {
                await database.SaveChangesAsync(ct);
            }
            catch (DbUpdateException exception) when (
                exception.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
            {
                // Another request queued analysis for this submission first.
            }
        }
        if (renderPanel)
            return await SubmissionAnalysisStatus(id, ct);
        return RedirectToAction(nameof(Submission), new { id });
    }

    [HttpGet, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> SubmissionAnalysisStatus([FromRoute] int id, CancellationToken ct)
    {
        var submission = await GetOwnedSubmissionAsync(id, ct);
        return submission == null ? NotFound() : PartialView("_SubmissionAnalysisPanel", await GetAnalysisPanelAsync(submission, ct));
    }

    private Task<Submission?> GetOwnedSubmissionAsync(int id, CancellationToken ct) =>
        database.Submissions.AsNoTracking().SingleOrDefaultAsync(
            s => s.Id == id && s.Assignment.Course.TeacherId == UserId, ct);

    private async Task<SubmissionAnalysisPanel> GetAnalysisPanelAsync(Submission submission, CancellationToken ct)
    {
        var latest = await database.AIAnalyses.AsNoTracking().Include(a => a.Findings).Where(a => a.SubmissionId == submission.Id)
            .OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);
        return new(submission.Id, SubmissionAnalysisArchive.HasZip(submission), latest,
            latest != null && latest.SubmissionVersion != submission.UpdatedAt);
    }
}

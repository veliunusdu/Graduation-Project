using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Security;
using HomeworkPlatform.Web.Services;
using HomeworkPlatform.Web.Services.AI;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
namespace HomeworkPlatform.Web.Controllers;

[Authorize(Roles = AppRoles.Teacher)]
public class TeacherController(ApplicationDbContext database, UserManager<ApplicationUser> users, TeacherAnalyticsReader analytics,
    StudentSummaryWriter summaryWriter) : Controller
{
    private string UserId => users.GetUserId(User)!;

    [HttpGet] public async Task<IActionResult> Search(string? q)
    {
        q = (q ?? "").Trim();
        if (q.Length > 200) q = q[..200];
        var courses = database.Courses.AsNoTracking().Where(c => c.TeacherId == UserId);
        var assignments = database.Assignments.AsNoTracking().Include(a => a.Course).Where(a => a.Course.TeacherId == UserId);
        if (q.Length == 0) return View(new TeacherSearchViewModel(q, [], []));
        var term = q.ToLowerInvariant();
        return View(new TeacherSearchViewModel(q,
            await courses.Where(c => c.Name.ToLower().Contains(term) || c.Description.ToLower().Contains(term)).OrderBy(c => c.Name).Take(100).ToListAsync(),
            await assignments.Where(a => a.Title.ToLower().Contains(term) || a.Description.ToLower().Contains(term)).OrderBy(a => a.Title).Take(100).ToListAsync()));
    }

    [HttpGet] public async Task<IActionResult> Submissions()
    {
        var rows = await (from s in database.Submissions.AsNoTracking().Include(s => s.Assignment).ThenInclude(a => a.Course)
            join student in database.Users.AsNoTracking() on s.StudentId equals student.Id
            where s.Assignment.Course.TeacherId == UserId
            orderby s.UpdatedAt descending
            select new TeacherSubmissionRow(s, (student.FirstName + " " + student.LastName).Trim(), student.Email ?? "")).ToListAsync();
        return View(rows);
    }

    [HttpGet, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Analytics([FromQuery] int? courseId, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest();
        var report = await analytics.OverviewAsync(UserId, courseId, ct);
        return report == null ? NotFound() : View(report);
    }

    [HttpGet, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> AnalyticsData([FromQuery] int? courseId, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest();
        var report = await analytics.OverviewAsync(UserId, courseId, ct);
        return report == null ? NotFound() : Ok(report);
    }

    [HttpGet, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> StudentAnalytics([FromRoute] string? id, [FromQuery] int? courseId, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest();
        if (string.IsNullOrEmpty(id)) return NotFound();
        var report = await analytics.StudentAsync(UserId, id, courseId, ct);
        return report == null ? NotFound() : View(report with { Summary = await SavedSummaryAsync(id, courseId, ct) });
    }

    // Writes a new AI draft into the text box. Nothing is stored until the teacher saves it.
    [HttpPost]
    public async Task<IActionResult> StudentAnalytics([FromRoute] string? id, [FromQuery] int? courseId, [FromForm] string? text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(id)) return NotFound();
        var report = await analytics.StudentAsync(UserId, id, courseId, ct);
        if (report == null) return NotFound();
        var saved = await SavedSummaryAsync(id, courseId, ct);
        var draft = await summaryWriter.DraftAsync(report, ct);
        return View(report with
        {
            Summary = draft != null ? new(draft, saved.SavedAt, IsDraft: true)
                : saved with { Text = text ?? saved.Text, Error = "The AI service could not write a summary. Check that it is running and try again. You can also write the summary yourself." }
        });
    }

    [HttpPost]
    public async Task<IActionResult> SaveStudentSummary([FromRoute] string? id, [FromQuery] int? courseId, [FromForm] string? text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(id)) return NotFound();
        var report = await analytics.StudentAsync(UserId, id, courseId, ct);
        if (report == null) return NotFound();
        text = text?.Trim() ?? "";
        if (text.Length > StudentSummary.MaxLength)
            return View(nameof(StudentAnalytics), report with
            {
                Summary = (await SavedSummaryAsync(id, courseId, ct)) with { Text = text, Error = $"Keep the summary to {StudentSummary.MaxLength} characters." }
            });
        var teacherId = UserId;
        var summary = await database.StudentSummaries.SingleOrDefaultAsync(s => s.TeacherId == teacherId && s.StudentId == id && s.CourseId == courseId, ct);
        if (text.Length == 0)
        {
            if (summary != null) database.StudentSummaries.Remove(summary);
        }
        else
        {
            if (summary == null) database.StudentSummaries.Add(summary = new() { TeacherId = teacherId, StudentId = id, CourseId = courseId });
            summary.Text = text; summary.UpdatedAt = DateTime.UtcNow;
        }
        await database.SaveChangesAsync(ct);
        return RedirectToAction(nameof(StudentAnalytics), null, new { id, courseId }, "summary");
    }

    [HttpGet, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> ExportAnalytics([FromQuery] int? courseId, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest();
        var sheet = await analytics.GradeSheetAsync(UserId, courseId, ct);
        return sheet == null ? NotFound() : File(AnalyticsWorkbook.Create(sheet, courseId == null), AnalyticsWorkbook.ContentType,
            $"edupilot-analytics-{DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}.xlsx");
    }

    private async Task<StudentSummaryPanel> SavedSummaryAsync(string studentId, int? courseId, CancellationToken ct)
    {
        var teacherId = UserId;
        var saved = await database.StudentSummaries.AsNoTracking()
            .SingleOrDefaultAsync(s => s.TeacherId == teacherId && s.StudentId == studentId && s.CourseId == courseId, ct);
        return new(saved?.Text ?? "", saved?.UpdatedAt);
    }

    [HttpGet] public async Task<IActionResult> Index()
    {
        var user = await users.GetUserAsync(User);
        if (user == null) return Challenge();
        var courses = await database.Courses.AsNoTracking().Where(c => c.TeacherId == user.Id).OrderBy(c => c.Name).ToListAsync();
        var counts = await database.StudentCourses.Where(e => e.Course.TeacherId == user.Id)
            .GroupBy(e => e.CourseId).ToDictionaryAsync(g => g.Key, g => g.Count());
        return View(new DashboardViewModel(user, courses) { EnrollmentCounts = counts, PendingReviews = await database.Submissions.CountAsync(s => s.Assignment.Course.TeacherId == user.Id && s.ReviewedAt == null) });
    }
}

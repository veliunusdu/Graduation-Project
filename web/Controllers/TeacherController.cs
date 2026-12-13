using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
namespace HomeworkPlatform.Web.Controllers;

[Authorize(Roles = AppRoles.Teacher)]
public class TeacherController(ApplicationDbContext database, UserManager<ApplicationUser> users) : Controller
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
        var report = await ReadAnalyticsAsync(courseId, ct);
        return report == null ? NotFound() : View(report);
    }

    [HttpGet, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> AnalyticsData([FromQuery] int? courseId, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest();
        var report = await ReadAnalyticsAsync(courseId, ct);
        return report == null ? NotFound() : Ok(report);
    }

    private async Task<TeacherAnalyticsViewModel?> ReadAnalyticsAsync(int? courseId, CancellationToken ct)
    {
        var teacherId = UserId;
        var ownedCourses = database.Courses.AsNoTracking().Where(course => course.TeacherId == teacherId);
        var options = await ownedCourses.OrderBy(course => course.Name).ThenBy(course => course.Id)
            .Select(course => new AnalyticsCourse(course.Id, course.Name)).ToListAsync(ct);
        if (courseId.HasValue && !options.Any(course => course.Id == courseId.Value)) return null;

        var scopedCourses = courseId.HasValue ? ownedCourses.Where(course => course.Id == courseId.Value) : ownedCourses;
        var submissions = database.Submissions.AsNoTracking()
            .Where(submission => scopedCourses.Any(course => course.Id == submission.Assignment.CourseId));
        var counts = await submissions.GroupBy(submission => submission.Assignment.CourseId)
            .Select(group => new { CourseId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.CourseId, row => row.Count, ct);

        var latest = from analysis in database.AIAnalyses.AsNoTracking()
            join submission in submissions on analysis.SubmissionId equals submission.Id
            where analysis.SubmissionVersion == submission.UpdatedAt &&
                !database.AIAnalyses.Any(newer => newer.SubmissionId == analysis.SubmissionId
                    && newer.SubmissionVersion == analysis.SubmissionVersion && newer.Id > analysis.Id)
            select analysis;
        var reportable = latest.Where(analysis => analysis.Status == AnalysisStatus.Completed || analysis.Status == AnalysisStatus.Partial);
        var analyzed = await reportable.GroupBy(analysis => analysis.Submission.Assignment.CourseId)
            .Select(group => new
            {
                CourseId = group.Key,
                Completed = group.Count(analysis => analysis.Status == AnalysisStatus.Completed),
                Partial = group.Count(analysis => analysis.Status == AnalysisStatus.Partial)
            }).ToDictionaryAsync(row => row.CourseId, ct);
        var issues = await database.AIAnalysisFindings.AsNoTracking()
            .Where(finding => reportable.Any(analysis => analysis.Id == finding.AIAnalysisId))
            .GroupBy(finding => new { finding.Category, finding.Severity })
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key.Category).ThenBy(group => group.Key.Severity)
            .Select(group => new AnalyticsIssue(group.Key.Category, group.Key.Severity, group.Count()))
            .Take(10).ToListAsync(ct);
        var courses = options.Where(course => !courseId.HasValue || course.Id == courseId.Value)
            .Select(course =>
            {
                var results = analyzed.GetValueOrDefault(course.Id);
                return new AnalyticsCourseTotals(course.Id, course.Name, counts.GetValueOrDefault(course.Id),
                    results?.Completed ?? 0, results?.Partial ?? 0);
            }).ToList();
        return new(courseId, options, courses, issues);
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

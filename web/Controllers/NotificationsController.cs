using System.Security.Claims;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Security;
using HomeworkPlatform.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
namespace HomeworkPlatform.Web.Controllers;

[Authorize(Roles = AppRoles.Teacher + "," + AppRoles.Student)]
public class NotificationsController(ApplicationDbContext database, NotificationCenter notifications) : Controller
{
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet] public async Task<IActionResult> Index() => View(await notifications.LatestAsync(UserId));

    [HttpGet] public async Task<IActionResult> Open([FromRoute] int id)
    {
        if (await notifications.OpenAsync(UserId, id) is not { } notification) return NotFound();
        if (notification.Kind is NotificationKind.NewAssignment or NotificationKind.DueSoon)
            return RedirectToAction("Details", "StudentWork", new { id = notification.AssignmentId });
        // Withdrawing and submitting again replaces the submission, so the current one is looked up here.
        var studentId = notification.StudentId ?? UserId;
        var submissionId = await database.Submissions.Where(s => s.AssignmentId == notification.AssignmentId && s.StudentId == studentId)
            .Select(s => (int?)s.Id).SingleOrDefaultAsync();
        if (notification.Kind == NotificationKind.NewSubmission) return RedirectToAction("Submission", "Assignments", new { id = submissionId });
        return submissionId.HasValue ? RedirectToAction("Details", "Submissions", new { id = submissionId })
            : RedirectToAction("Details", "StudentWork", new { id = notification.AssignmentId });
    }

    [HttpPost] public async Task<IActionResult> MarkAllRead()
    {
        await notifications.MarkAllReadAsync(UserId);
        return RedirectToAction(nameof(Index));
    }
}

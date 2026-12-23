using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models;
using HomeworkPlatform.Web.Models.Domain;
using Microsoft.EntityFrameworkCore;
namespace HomeworkPlatform.Web.Services;

/// <summary>
/// In-app notifications. The Add methods only add to the current unit of work, so a notification is
/// saved together with the change it reports, or not at all.
/// </summary>
public class NotificationCenter(ApplicationDbContext database)
{
    private const int ReminderDays = 2;
    private const int PageSize = 50;

    public async Task AddNewAssignmentAsync(Assignment assignment)
    {
        var students = await database.StudentCourses.Where(e => e.CourseId == assignment.CourseId && e.Course.IsActive)
            .Select(e => e.StudentId).ToListAsync();
        database.Notifications.AddRange(students.Select(id =>
            new Notification { UserId = id, Kind = NotificationKind.NewAssignment, Assignment = assignment }));
    }

    public Task AddGradedAsync(Submission submission) =>
        ReplaceUnreadAsync(new() { UserId = submission.StudentId, Kind = NotificationKind.Graded, AssignmentId = submission.AssignmentId });

    public async Task AddNewSubmissionAsync(Submission submission)
    {
        var teacherId = await database.Assignments.Where(a => a.Id == submission.AssignmentId).Select(a => a.Course.TeacherId).SingleAsync();
        await ReplaceUnreadAsync(new() { UserId = teacherId, Kind = NotificationKind.NewSubmission,
            AssignmentId = submission.AssignmentId, StudentId = submission.StudentId });
    }

    // Repeating the same event moves it to the top instead of filling the list.
    private async Task ReplaceUnreadAsync(Notification notification)
    {
        await database.Notifications.Where(n => n.UserId == notification.UserId && n.Kind == notification.Kind
            && n.AssignmentId == notification.AssignmentId && n.StudentId == notification.StudentId && n.ReadAt == null).ExecuteDeleteAsync();
        database.Notifications.Add(notification);
    }

    public async Task<int> CountUnreadAsync(string userId)
    {
        await AddDueRemindersAsync(userId);
        return await Visible(userId).CountAsync(n => n.ReadAt == null);
    }

    public async Task<List<NotificationRow>> LatestAsync(string userId)
    {
        await AddDueRemindersAsync(userId);
        var rows = await (from n in Visible(userId).AsNoTracking()
            join user in database.Users.AsNoTracking() on n.StudentId equals user.Id into students
            from student in students.DefaultIfEmpty()
            orderby n.CreatedAt descending, n.Id descending
            select new
            {
                n.Id, n.Kind, n.Assignment.Title, Course = n.Assignment.Course.Name, n.DueDate, n.CreatedAt, n.ReadAt,
                First = student == null ? null : student.FirstName, Last = student == null ? null : student.LastName,
                Email = student == null ? null : student.Email
            }).Take(PageSize).ToListAsync();
        return rows.Select(n =>
        {
            var name = $"{n.First} {n.Last}".Trim();
            return new NotificationRow(n.Id, n.Kind, n.Title, n.Course, name.Length > 0 ? name : n.Email, n.DueDate, n.CreatedAt, n.ReadAt == null);
        }).ToList();
    }

    /// <summary>Marks one notification as read and returns it, or null when it is not this user's.</summary>
    public async Task<Notification?> OpenAsync(string userId, int id)
    {
        var notification = await Visible(userId).AsNoTracking().SingleOrDefaultAsync(n => n.Id == id);
        if (notification != null) await MarkReadAsync(database.Notifications.Where(n => n.Id == id));
        return notification;
    }

    public Task MarkAllReadAsync(string userId) => MarkReadAsync(database.Notifications.Where(n => n.UserId == userId));

    private static Task MarkReadAsync(IQueryable<Notification> notifications)
    {
        var now = DateTime.UtcNow;
        return notifications.Where(n => n.ReadAt == null).ExecuteUpdateAsync(set => set.SetProperty(n => n.ReadAt, now));
    }

    // Leaves out what the user can no longer open, and reminders that are done, past or about an old date.
    private IQueryable<Notification> Visible(string userId)
    {
        var today = DateTime.UtcNow.Date;
        return database.Notifications.Where(n => n.UserId == userId
            && (n.Kind == NotificationKind.NewSubmission
                ? n.Assignment.Course.TeacherId == userId
                    && database.Submissions.Any(s => s.AssignmentId == n.AssignmentId && s.StudentId == n.StudentId)
                : n.Assignment.Course.IsActive
                    && database.StudentCourses.Any(e => e.CourseId == n.Assignment.CourseId && e.StudentId == userId))
            && (n.Kind != NotificationKind.DueSoon || (n.DueDate == n.Assignment.DueDate && n.DueDate >= today
                && !database.Submissions.Any(s => s.AssignmentId == n.AssignmentId && s.StudentId == userId))));
    }

    // Reminders appear when the student uses the site, so no background job is needed. The insert skips the
    // change tracker (which may hold a failed save of the current page) and the unique index drops duplicates.
    private async Task AddDueRemindersAsync(string userId)
    {
        var today = DateTime.UtcNow.Date;
        var end = today.AddDays(ReminderDays + 1);
        var due = await database.Assignments.AsNoTracking()
            .Where(a => a.DueDate >= today && a.DueDate < end && a.Course.IsActive
                && database.StudentCourses.Any(e => e.CourseId == a.CourseId && e.StudentId == userId)
                && !database.Submissions.Any(s => s.AssignmentId == a.Id && s.StudentId == userId)
                && !database.Notifications.Any(n => n.UserId == userId && n.AssignmentId == a.Id && n.DueDate == a.DueDate))
            .Select(a => new { a.Id, a.DueDate }).ToListAsync();
        foreach (var item in due)
            await database.Database.ExecuteSqlAsync($"""
                INSERT OR IGNORE INTO "Notifications" ("UserId", "Kind", "AssignmentId", "DueDate", "CreatedAt")
                VALUES ({userId}, {(int)NotificationKind.DueSoon}, {item.Id}, {item.DueDate}, {DateTime.UtcNow})
                """);
    }
}

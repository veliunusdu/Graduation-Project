using System.Globalization;
using HomeworkPlatform.Web.Models.Domain;
namespace HomeworkPlatform.Web.Models;

public sealed record NotificationRow(int Id, NotificationKind Kind, string AssignmentTitle, string CourseName, string? StudentName,
    DateTime? DueDate, DateTime CreatedAt, bool Unread)
{
    public string Text => Kind switch
    {
        NotificationKind.NewAssignment => $"New assignment: {AssignmentTitle}",
        NotificationKind.DueSoon => $"{AssignmentTitle} is due {DueLabel}",
        NotificationKind.Graded => $"Your work on {AssignmentTitle} was graded",
        _ => $"{StudentName} submitted {AssignmentTitle}"
    };
    public string Icon => Kind switch
    {
        NotificationKind.NewAssignment => "file",
        NotificationKind.DueSoon => "calendar",
        NotificationKind.Graded => "check",
        _ => "send"
    };
    private string DueLabel => (DueDate!.Value.Date - DateTime.UtcNow.Date).Days switch
    {
        0 => "today",
        1 => "tomorrow",
        _ => "on " + DueDate.Value.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)
    };
}

namespace HomeworkPlatform.Web.Models.Domain;

public enum NotificationKind { NewAssignment, DueSoon, Graded, NewSubmission }

/// <summary>
/// An in-app message for one user. Only the facts are stored; the text is written when it is shown,
/// so it always uses the current assignment title.
/// </summary>
public class Notification
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public NotificationKind Kind { get; set; }
    public int AssignmentId { get; set; }
    public Assignment Assignment { get; set; } = null!;
    /// <summary>The student who submitted, for <see cref="NotificationKind.NewSubmission"/>.</summary>
    public string? StudentId { get; set; }
    /// <summary>The date a <see cref="NotificationKind.DueSoon"/> reminder is about; a moved date gets its own reminder.</summary>
    public DateTime? DueDate { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ReadAt { get; set; }
}

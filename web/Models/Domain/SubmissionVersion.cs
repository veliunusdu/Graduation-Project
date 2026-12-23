using System.ComponentModel.DataAnnotations;
namespace HomeworkPlatform.Web.Models.Domain;

/// <summary>
/// A graded submission as it was before the student replaced or withdrew it.
/// It belongs to the assignment and student, so it also survives a withdrawal.
/// </summary>
public class SubmissionVersion
{
    public int Id { get; set; }
    public int AssignmentId { get; set; }
    public Assignment Assignment { get; set; } = null!;
    public string StudentId { get; set; } = "";
    [MaxLength(100000)] public string Content { get; set; } = "";
    [MaxLength(39)] public string? StoredFileName { get; set; }
    [MaxLength(200)] public string? OriginalFileName { get; set; }
    public long? FileSize { get; set; }
    public DateTime SubmittedAt { get; set; }
    public DateTime ReviewedAt { get; set; }
    public int? TeacherGrade { get; set; }
    [MaxLength(10000)] public string? TeacherFeedback { get; set; }
    public List<RubricScore> RubricScores { get; set; } = [];

    /// <summary>Returns null for work that was never graded; only graded versions are kept.</summary>
    public static SubmissionVersion? From(Submission submission) => submission.ReviewedAt is not { } reviewedAt ? null : new()
    {
        AssignmentId = submission.AssignmentId, StudentId = submission.StudentId, Content = submission.Content,
        StoredFileName = submission.StoredFileName, OriginalFileName = submission.OriginalFileName, FileSize = submission.FileSize,
        SubmittedAt = submission.UpdatedAt, ReviewedAt = reviewedAt, TeacherGrade = submission.TeacherGrade,
        TeacherFeedback = submission.TeacherFeedback, RubricScores = [.. submission.RubricScores]
    };
}

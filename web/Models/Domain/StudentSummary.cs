using System.ComponentModel.DataAnnotations;
namespace HomeworkPlatform.Web.Models.Domain;

/// <summary>A teacher's own saved note about a student. Never shown to students.</summary>
public class StudentSummary
{
    public const int MaxLength = 4000;

    public int Id { get; set; }
    public string TeacherId { get; set; } = "";
    public string StudentId { get; set; } = "";
    /// <summary>Null when the summary covers all of the teacher's courses.</summary>
    public int? CourseId { get; set; }
    [MaxLength(MaxLength)] public string Text { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

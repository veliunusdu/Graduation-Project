using System.ComponentModel.DataAnnotations;

namespace HomeworkPlatform.Web.Models.Domain;

public class TutorTurn
{
    public int Id { get; set; }
    [Required] public string StudentId { get; set; } = "";
    public int CourseId { get; set; }
    public Course Course { get; set; } = null!;
    public int? AssignmentId { get; set; }
    public Assignment? Assignment { get; set; }
    public int Sequence { get; set; }
    [Required, MaxLength(64)] public string SubmissionId { get; set; } = "";
    [Required, MaxLength(4000)] public string Question { get; set; } = "";
    [Required, MaxLength(6000)] public string Explanation { get; set; } = "";
    [Required, MaxLength(1000)] public string NextStep { get; set; } = "";
    [Required, MaxLength(32)] public string Status { get; set; } = "";
    [Required, MaxLength(12000)] public string CitationsJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

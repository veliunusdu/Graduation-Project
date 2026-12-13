using System.ComponentModel.DataAnnotations;
namespace HomeworkPlatform.Web.Models.Domain;
public class Assignment
{
    public int Id { get; set; }
    public int CourseId { get; set; }
    public Course Course { get; set; } = null!;
    [Required, MaxLength(200)] public string Title { get; set; } = "";
    [MaxLength(10000)] public string Description { get; set; } = "";
    public Difficulty Difficulty { get; set; } = Difficulty.Beginner;
    public DateTime? DueDate { get; set; }
    public bool CreatedByAI { get; set; }
    public Guid? AIDraftId { get; set; }
    [MaxLength(4000)] public string LearningObjectives { get; set; } = "";
    public List<AssignmentAttachment> Attachments { get; set; } = [];
    public List<AssignmentRequirement> Requirements { get; set; } = [];
    public List<AssignmentRubricCriterion> RubricCriteria { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

using System.ComponentModel.DataAnnotations;
namespace HomeworkPlatform.Web.Models.Work;
public class ReviewForm
{
    [Required, StringLength(10000)] public string Feedback { get; set; } = "";
    /// <summary>Used only when the assignment has no rubric.</summary>
    [Required, Range(0,100)] public int? Grade { get; set; }
    /// <summary>Points by rubric criterion id.</summary>
    public Dictionary<int, int?> Scores { get; set; } = [];
}

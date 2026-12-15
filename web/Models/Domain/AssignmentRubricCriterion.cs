namespace HomeworkPlatform.Web.Models.Domain;

public class AssignmentRubricCriterion
{
    public int Id { get; set; }
    public int AssignmentId { get; set; }
    public int Order { get; set; }
    public string Criterion { get; set; } = "";
    public string Description { get; set; } = "";
    public int Points { get; set; }
}

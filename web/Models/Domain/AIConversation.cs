namespace HomeworkPlatform.Web.Models.Domain;

public class AIConversation
{
    public int Id { get; set; }
    public string StudentId { get; set; } = "";
    public int CourseId { get; set; }
    public int? AssignmentId { get; set; }
    public int TurnCount { get; set; }
    public List<AIMessage> Messages { get; set; } = [];
}

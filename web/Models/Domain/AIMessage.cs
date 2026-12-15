namespace HomeworkPlatform.Web.Models.Domain;

public class AIMessage
{
    public int Id { get; set; }
    public int AIConversationId { get; set; }
    public int Turn { get; set; }
    public bool IsAssistant { get; set; }
    public string Content { get; set; } = "";
    public string? NextStep { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

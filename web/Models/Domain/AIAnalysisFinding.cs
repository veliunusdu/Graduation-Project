namespace HomeworkPlatform.Web.Models.Domain;

public class AIAnalysisFinding
{
    public int Id { get; set; }
    public int AIAnalysisId { get; set; }
    public AIAnalysis Analysis { get; set; } = null!;
    public string FindingId { get; set; } = "";
    public string AgentType { get; set; } = "";
    public string Category { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Status { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Evidence { get; set; } = "";
    public string Suggestion { get; set; } = "";
}

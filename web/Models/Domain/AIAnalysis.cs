namespace HomeworkPlatform.Web.Models.Domain;

public enum AnalysisStatus { Pending, Running, Completed, Partial, Failed }

public class AIAnalysis
{
    public const int MaxFeedbackDraftLength = 10000;

    public int Id { get; set; }
    public int SubmissionId { get; set; }
    public Submission Submission { get; set; } = null!;
    public Guid RequestId { get; set; } = Guid.NewGuid();
    public DateTime SubmissionVersion { get; set; }
    public AnalysisStatus Status { get; set; } = AnalysisStatus.Pending;
    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? OverallSummary { get; set; }
    public string? FeedbackDraft { get; set; }
    public int? SuggestedGrade { get; set; }
    public string? ModelVersion { get; set; }
    public List<AIAnalysisFinding> Findings { get; set; } = [];
}

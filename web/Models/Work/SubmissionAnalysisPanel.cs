using HomeworkPlatform.Web.Models.Domain;

namespace HomeworkPlatform.Web.Models.Work;

public record SubmissionAnalysisPanel(int SubmissionId, bool CanAnalyze, AIAnalysis? Analysis, bool IsPreviousVersion)
{
    public bool IsActive => Analysis?.Status is AnalysisStatus.Pending or AnalysisStatus.Running;
    public bool CanPrefill => !IsPreviousVersion && Analysis?.Status == AnalysisStatus.Completed;
    public string? Message => Analysis?.ErrorCode switch
    {
        "interrupted" => "Analysis was interrupted. Start it again when ready.",
        "submission_changed" => "The submission changed during analysis. Start an analysis of the new version.",
        "invalid_archive" => "The stored ZIP could not be read safely. Ask for a new submission.",
        "no_sources" => "No supported UTF-8 source files were found in the ZIP.",
        "missing_instructions" => "Add instructions or requirements to the assignment before running analysis.",
        "endpoint_unavailable" => "The Python submission-analysis endpoint is unavailable.",
        "service_error" => "The AI service could not complete this request. Try again later.",
        "invalid_response" => "The AI service returned an invalid analysis result.",
        "partial_result" => "Some analysis agents did not complete.",
        "analysis_failed" => "The analysis agents could not complete the review.",
        "processing_failed" => "The submission could not be processed.",
        _ => null
    };
}

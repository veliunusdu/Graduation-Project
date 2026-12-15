using System.Text.Json;
using System.Text.Json.Serialization;
using HomeworkPlatform.Web.Models.Domain;
using static HomeworkPlatform.Web.Services.AI.SubmissionAnalysisArchive;

namespace HomeworkPlatform.Web.Services.AI;

internal static class SubmissionAnalysisContract
{
    public const string Version = "1.0.0";
    public const string Endpoint = "api/v1/submission-analyses";
    private static readonly string[] AnalysisAgents = ["requirement", "code_review", "security"];
    private static readonly string[] Agents = [.. AnalysisAgents, "judge", "feedback"];
    private static readonly HashSet<string> Categories = new(StringComparer.Ordinal)
    {
        "requirements", "architecture", "readability", "separation_of_concerns", "duplication",
        "error_handling", "validation", "database_usage", "authentication_authorization", "file_handling",
        "credentials", "sql_injection", "sensitive_data_exposure", "other"
    };

    internal record Requirement(string RequirementId, string Title, string Description);
    internal record RubricItem(string RubricId, string RequirementId, string Criterion, decimal Weight);
    internal record Context(int AssignmentId, int CourseId, string Title, string Description, string EducationLevel,
        int GradeLevel, List<Requirement> Requirements, List<RubricItem> Rubric);
    internal record Request(string ContractVersion, string RequestId, int SubmissionId, Context Assignment,
        string[] RequestedAgents, string FeedbackLanguage, List<SourceFile> SourceFiles, Manifest SourceManifest);
    internal record AgentRun(string AgentType, string Status);
    internal record Evidence(string? FilePath, int? LineStart, int? LineEnd, string? Excerpt);
    internal record Finding(string? FindingId, string? AgentType, string? Category, string? Severity, string? Status,
        string? RequirementId, string? Title, string? Description, List<Evidence?>? Evidence, string? Suggestion,
        List<string>? ContributingAgents);
    internal record ModelIdentity(string? Name, string? Digest);
    internal record Metadata(List<ModelIdentity?>? ModelVersions);
    internal record Response(string? ContractVersion, string? RequestId, string? AnalysisId, int SubmissionId,
        string? Status, List<AgentRun?>? AgentRuns, JsonElement RequirementResults, List<Finding?>? Findings,
        string? OverallSummary, Metadata? Metadata, string? FeedbackDraft = null,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] int? SuggestedGrade = null);
    internal record ValidatedResult(AnalysisStatus Status, string? OverallSummary, string? ModelVersion,
        List<AIAnalysisFinding> Findings, string? FeedbackDraft, int? SuggestedGrade);

    public static Request Create(AIAnalysis analysis, Result archive)
    {
        var assignment = analysis.Submission.Assignment;
        var instructions = assignment.Description.Trim();
        var requirements = assignment.Requirements.OrderBy(r => r.Order).ToList();
        var items = requirements.Select(r => new Requirement($"req-{r.Id}", r.Title,
            string.IsNullOrWhiteSpace(r.Description) ? r.Title : r.Description)).ToList();

        if (items.Count == 0 && instructions.Length == 0)
            throw new InvalidOperationException("The assignment has no instructions for analysis.");
        if (instructions.Length == 0)
            instructions = string.Join('\n', items.Select(item => item.Description));
        if (items.Count == 0)
            items.Add(new("assignment-instructions", assignment.Title, instructions));

        var rubric = BuildRubric(assignment, items, requirements);
        var context = new Context(assignment.Id, assignment.CourseId, assignment.Title, instructions,
            assignment.Course.EducationLevel.ToString(), assignment.Course.GradeLevel, items, rubric);
        return new(Version, analysis.RequestId.ToString("N"), analysis.SubmissionId, context, Agents, "en",
            archive.SourceFiles, archive.SourceManifest);
    }

    private static List<RubricItem> BuildRubric(Assignment assignment, List<Requirement> items,
        List<AssignmentRequirement> requirements)
    {
        if (assignment.RubricCriteria.Count > 0)
        {
            // Published rubric criteria apply to the assignment as a whole; the form has no per-requirement links.
            const string rubricScope = "assignment-rubric";
            items.Add(new(rubricScope, "Assignment rubric", "Assess the submission against the grading criteria."));
            var totalPoints = assignment.RubricCriteria.Sum(r => r.Points);
            return assignment.RubricCriteria.OrderBy(r => r.Order).Select(r => new RubricItem(
                $"rubric-{r.Id}", rubricScope, $"{r.Criterion}: {r.Description}", 100m * r.Points / totalPoints)).ToList();
        }
        if (requirements.Count == 0)
            return [new("rubric-instructions", items[0].RequirementId, "Follows the assignment instructions", 100)];
        var totalWeight = requirements.Sum(r => r.Weight);
        return requirements.Select(r => new RubricItem($"rubric-req-{r.Id}", $"req-{r.Id}", r.Title,
            100m * r.Weight / totalWeight)).ToList();
    }

    public static ValidatedResult? ValidateResult(Request request, Response? response)
    {
        if (response == null || response.ContractVersion != Version || response.RequestId != request.RequestId
            || response.SubmissionId != request.SubmissionId || string.IsNullOrWhiteSpace(response.AnalysisId)
            || response.AgentRuns?.Count != request.RequestedAgents.Length || response.Findings is not { Count: <= 200 }
            || response.RequirementResults.ValueKind != JsonValueKind.Array || response.OverallSummary?.Length > 6000
            || response.FeedbackDraft?.Length > AIAnalysis.MaxFeedbackDraftLength
            || response.SuggestedGrade is < 0 or > 100)
            return null;
        var runs = response.AgentRuns;
        if (!request.RequestedAgents.All(agent => runs.Count(run => run?.AgentType == agent) == 1)
            || runs.Any(run => run?.Status is not ("completed" or "failed" or "skipped")))
            return null;
        var completed = runs.Where(run => run!.Status == "completed").Select(run => run!.AgentType)
            .ToHashSet(StringComparer.Ordinal);
        var completedAnalysisAgents = AnalysisAgents.Count(completed.Contains);
        if ((completed.Contains("judge") && completedAnalysisAgents != AnalysisAgents.Length)
            || (completed.Contains("feedback") && !completed.Contains("judge")))
            return null;
        AnalysisStatus? status = response.Status switch
        {
            "completed" when completed.Count == request.RequestedAgents.Length => AnalysisStatus.Completed,
            "partial" when completedAnalysisAgents > 0 && completed.Count < request.RequestedAgents.Length => AnalysisStatus.Partial,
            "failed" when completedAnalysisAgents == 0 => AnalysisStatus.Failed,
            _ => null
        };
        if (status == null || (status == AnalysisStatus.Failed && response.Findings.Count != 0)) return null;

        var modelVersions = response.Metadata?.ModelVersions ?? [];
        if (modelVersions.Count > 10 || modelVersions.Any(model => model == null || !ValidIdentifier(model.Name, 120)
            || (model.Digest != null && !ValidIdentifier(model.Digest, 150))))
            return null;
        var models = string.Join(", ", modelVersions
            .Select(model => model!.Digest == null ? model.Name! : $"{model.Name} ({model.Digest})")
            .Distinct(StringComparer.Ordinal));
        if (models.Length > 2048) return null;

        var findings = ReadFindings(request, response.Findings, completed);
        var feedback = status == AnalysisStatus.Completed && !string.IsNullOrWhiteSpace(response.FeedbackDraft)
            ? response.FeedbackDraft.Trim() : null;
        return findings == null ? null : new(status.Value, response.OverallSummary?.Trim(),
            models.Length == 0 ? null : models, findings, feedback,
            status == AnalysisStatus.Completed ? response.SuggestedGrade : null);
    }

    private static List<AIAnalysisFinding>? ReadFindings(Request request, List<Finding?> findings, HashSet<string> completed)
    {
        var sourceLines = request.SourceFiles.ToDictionary(file => file.Path,
            file => file.Content.Count(c => c == '\n') + (file.Content.EndsWith('\n') ? 0 : 1), StringComparer.Ordinal);
        var knownRequirements = request.Assignment.Requirements.Select(item => item.RequirementId).ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<AIAnalysisFinding>();
        foreach (var item in findings)
        {
            if (item == null || !ValidIdentifier(item.FindingId, 100) || !ids.Add(item.FindingId!)
                || item.AgentType == null || item.AgentType == "feedback" || !completed.Contains(item.AgentType)
                || item.Category == null || !Categories.Contains(item.Category)
                || item.Severity is not ("info" or "low" or "medium" or "high") || item.Status != "needs_review"
                || (item.RequirementId != null && !knownRequirements.Contains(item.RequirementId))
                || !HasText(item.Title, 200) || !HasText(item.Description, 6000) || !HasText(item.Suggestion, 4000)
                || item.ContributingAgents is not { Count: >= 1 and <= 3 } contributors
                || contributors.Distinct(StringComparer.Ordinal).Count() != contributors.Count
                || contributors.Any(agent => !AnalysisAgents.Contains(agent) || !completed.Contains(agent))
                || item.Evidence is not { Count: <= 16 } evidence
                || (evidence.Count == 0 && item.AgentType != "requirement"))
                return null;

            var locations = FormatEvidence(evidence, sourceLines);
            if (locations == null) return null;
            result.Add(new()
            {
                FindingId = item.FindingId!, AgentType = item.AgentType, Category = item.Category,
                Severity = item.Severity, Status = item.Status, Title = item.Title!.Trim(),
                Description = item.Description!.Trim(), Suggestion = item.Suggestion!.Trim(), Evidence = locations
            });
        }
        return result;
    }

    private static string? FormatEvidence(List<Evidence?> evidence, Dictionary<string, int> sourceLines)
    {
        var locations = new List<string>();
        foreach (var item in evidence)
        {
            if (item?.FilePath == null || !sourceLines.TryGetValue(item.FilePath, out var lineCount)
                || string.IsNullOrWhiteSpace(item.Excerpt))
                return null;
            if (item.LineStart == null && item.LineEnd == null)
                locations.Add(item.FilePath);
            else if (item.LineStart is > 0 && item.LineEnd >= item.LineStart && item.LineEnd <= lineCount)
                locations.Add(item.LineEnd == item.LineStart
                    ? $"{item.FilePath}:{item.LineStart}" : $"{item.FilePath}:{item.LineStart}–{item.LineEnd}");
            else
                return null;
        }
        // Retain source locations without duplicating uploaded code or possible secrets in the results table.
        var text = string.Join('\n', locations.Distinct(StringComparer.Ordinal));
        return text.Length <= 5000 ? text : null;
    }

    private static bool HasText(string? value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit;
    private static bool ValidIdentifier(string? value, int limit) =>
        HasText(value, limit) && !value!.Any(char.IsControl);
}

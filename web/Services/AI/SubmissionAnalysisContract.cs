using System.Text.Json;
using HomeworkPlatform.Web.Models.Domain;
using static HomeworkPlatform.Web.Services.AI.SubmissionAnalysisArchive;

namespace HomeworkPlatform.Web.Services.AI;

internal static class SubmissionAnalysisContract
{
    public const string Version = "1.0.0";
    public const string Endpoint = "api/v1/submission-analyses";
    private static readonly string[] Agents = ["requirement", "code_review", "security"];

    internal record Requirement(string RequirementId, string Title, string Description);
    internal record RubricItem(string RubricId, string RequirementId, string Criterion, decimal Weight);
    internal record Context(int AssignmentId, int CourseId, string Title, string Description, string EducationLevel,
        int GradeLevel, List<Requirement> Requirements, List<RubricItem> Rubric);
    internal record Request(string ContractVersion, string RequestId, int SubmissionId, Context Assignment,
        string[] RequestedAgents, string FeedbackLanguage, List<SourceFile> SourceFiles, Manifest SourceManifest);
    internal record AgentRun(string AgentType, string Status);
    internal record Response(string? ContractVersion, string? RequestId, string? AnalysisId, int SubmissionId,
        string? Status, List<AgentRun?>? AgentRuns, JsonElement RequirementResults, JsonElement Findings);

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

    public static AnalysisStatus? GetStatus(Request request, Response? response)
    {
        if (response == null || response.ContractVersion != Version || response.RequestId != request.RequestId
            || response.SubmissionId != request.SubmissionId || string.IsNullOrWhiteSpace(response.AnalysisId)
            || response.AgentRuns?.Count != Agents.Length || response.Findings.ValueKind != JsonValueKind.Array
            || response.RequirementResults.ValueKind != JsonValueKind.Array)
            return null;
        var runs = response.AgentRuns;
        if (!Agents.All(agent => runs.Count(run => run?.AgentType == agent) == 1)
            || runs.Any(run => run?.Status is not ("completed" or "failed" or "skipped")))
            return null;
        var completed = runs.Count(run => run!.Status == "completed");
        return response.Status switch
        {
            "completed" when completed == Agents.Length => AnalysisStatus.Completed,
            "partial" when completed > 0 && completed < Agents.Length => AnalysisStatus.Partial,
            "failed" when completed == 0 => AnalysisStatus.Failed,
            _ => null
        };
    }
}

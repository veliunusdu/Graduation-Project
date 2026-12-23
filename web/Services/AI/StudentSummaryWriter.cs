using HomeworkPlatform.Web.Models;
using HomeworkPlatform.Web.Models.Domain;
namespace HomeworkPlatform.Web.Services.AI;

/// <summary>Asks the AI service for a draft summary. Sends results only, never the student's name, email or work.</summary>
public class StudentSummaryWriter(AIServiceClient ai)
{
    private const int MaxAssignments = 20;

    public record AssignmentFact(string Title, string Status, int? Grade, double? ClassAverage, IReadOnlyList<int> EarlierGrades);
    public record CriterionFact(string Name, double Percent, double ClassPercent);
    public record Facts(double? Average, double? ClassAverage, int? LatestGrade, double? EarlierAverage, int Assigned, int Submitted,
        int Late, int OverdueMissing, List<AssignmentFact> Assignments, List<CriterionFact> Criteria,
        List<string> Strengths, List<string> Weaknesses, List<string> RecurringIssues);
    public record Reply(string? Summary);

    public async Task<string?> DraftAsync(StudentAnalyticsViewModel report, CancellationToken ct)
    {
        var student = report.Student;
        var facts = new Facts(Round(student.Average), Round(report.ClassAverage), student.LatestGrade, Round(student.EarlierAverage),
            student.Assigned, student.Submitted, student.Late, student.OverdueMissing,
            report.Assignments.TakeLast(MaxAssignments).Select(item => new AssignmentFact(item.Title, item.State switch
            {
                StudentAssignmentState.Graded => "graded",
                StudentAssignmentState.AwaitingReview => "awaiting_review",
                StudentAssignmentState.Overdue => "overdue",
                _ => "not_submitted"
            }, item.Grade, Round(item.ClassAverage), item.EarlierGrades)).ToList(),
            report.Criteria.Take(10).Select(item => new CriterionFact(item.Criterion, Round(item.Percent)!.Value, Round(item.ClassPercent)!.Value)).ToList(),
            report.Strengths.Select(area => area.Name).ToList(), report.Weaknesses.Select(area => area.Name).ToList(),
            report.RecurringIssues.Select(issue => issue.Category.Replace('_', ' ')).ToList());
        var result = await ai.PostJsonAsync<Facts, Reply>("students/summary", facts, ct);
        var text = result.Data?.Summary?.Trim();
        return result.Success && text is { Length: > 0 and <= StudentSummary.MaxLength } ? text : null;
    }

    private static double? Round(double? value) => value.HasValue ? Math.Round(value.Value, 1, MidpointRounding.AwayFromZero) : null;
}

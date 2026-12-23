using HomeworkPlatform.Web.Models.Domain;
namespace HomeworkPlatform.Web.Models;

/// <summary>A rubric criterion, or a graded assignment without a rubric, with the share of its points the student earned.</summary>
/// <param name="Context">Text that explains the topic; only used to find matching course materials.</param>
public sealed record ProgressTopic(string Name, double Percent, int Assignments, bool IsCriterion, Course Course, string Context)
{
    private const double StrongFrom = 80, WeakBelow = 70;
    public bool IsStrength => Percent >= StrongFrom;
    public bool NeedsWork => Percent < WeakBelow;
}

public sealed record StudyMaterial(int MaterialId, string FileName, string? Place, string Excerpt, IReadOnlyList<string> Words);
/// <summary>Materials to read for one topic; empty when no course material mentions it.</summary>
public sealed record StudySuggestion(ProgressTopic Topic, IReadOnlyList<StudyMaterial> Materials);

/// <summary>A student's own results. It never holds anything about other students.</summary>
public sealed record StudentProgressViewModel(int? CourseId, IReadOnlyList<Course> CourseOptions,
    IReadOnlyList<StudentAnalyticsAssignment> Assignments, IReadOnlyList<ProgressTopic> Topics)
{
    public IReadOnlyList<StudySuggestion> Suggestions { get; init; } = [];
    private IEnumerable<int> Grades => Assignments.Select(a => a.Grade).OfType<int>();
    public int Graded => Grades.Count();
    public int Submitted => Assignments.Count(a => a.SubmissionId.HasValue);
    public int Overdue => Assignments.Count(a => a.State == StudentAssignmentState.Overdue);
    public double? Average => Grades.Select(grade => (double?)grade).Average();
    public int? LatestGrade => Graded > 0 ? Grades.Last() : null;
    public double? Trend => LatestGrade - Grades.SkipLast(1).Select(grade => (double?)grade).Average();
    /// <summary>Strongest first.</summary>
    public IEnumerable<ProgressTopic> Strengths => Topics.Where(topic => topic.IsStrength).Reverse();
    /// <summary>Weakest first.</summary>
    public IEnumerable<ProgressTopic> ToImprove => Topics.Where(topic => topic.NeedsWork);
}

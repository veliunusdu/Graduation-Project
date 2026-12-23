namespace HomeworkPlatform.Web.Models;

public sealed record AnalyticsCourse(int Id, string Name);
public sealed record AnalyticsCourseTotals(int CourseId, string CourseName, int Submissions, int Completed, int Partial);
public sealed record AnalyticsIssue(string Category, string Severity, int Count, int Students);
public sealed record AnalyticsAssignmentAverage(int AssignmentId, string Title, string CourseName, int Graded, int Submitted, int Enrolled, double? Average);
public sealed record AnalyticsGradeBand(string Label, int Students);

public sealed record AnalyticsStudentRow(string StudentId, string Name, string Email, int Assigned, int Submitted, int Late,
    int OverdueMissing, int Graded, double? Average, int? LatestGrade, double? EarlierAverage, IReadOnlyList<string> AttentionReasons)
{
    public bool NeedsAttention => AttentionReasons.Count > 0;
    /// <summary>Latest grade minus the average of the earlier grades; null until there are two grades.</summary>
    public double? Trend => LatestGrade - EarlierAverage;
}

public sealed record TeacherAnalyticsViewModel(int? CourseId, IReadOnlyList<AnalyticsCourse> CourseOptions,
    IReadOnlyList<AnalyticsCourseTotals> Courses, IReadOnlyList<AnalyticsIssue> CommonIssues)
{
    public int Submissions => Courses.Sum(course => course.Submissions);
    public int Completed => Courses.Sum(course => course.Completed);
    public int Partial => Courses.Sum(course => course.Partial);

    public double? AverageGrade { get; init; }
    public int AwaitingReview { get; init; }
    public IReadOnlyList<AnalyticsAssignmentAverage> Assignments { get; init; } = [];
    public IReadOnlyList<AnalyticsGradeBand> GradeBands { get; init; } = [];
    public IReadOnlyList<AnalyticsStudentRow> Students { get; init; } = [];

    public int Assigned => Students.Sum(student => student.Assigned);
    public int Submitted => Students.Sum(student => student.Submitted);
    public double? SubmissionRate => Assigned == 0 ? null : 100.0 * Submitted / Assigned;
    public int NeedingAttention => Students.Count(student => student.NeedsAttention);
}

public enum StudentAssignmentState { NotSubmitted, Overdue, AwaitingReview, Graded }

public sealed record StudentAnalyticsAssignment(int AssignmentId, string Title, string CourseName, DateTime? DueDate,
    int? SubmissionId, DateTime? SubmittedAt, bool Late, StudentAssignmentState State, int? Grade, double? ClassAverage)
{
    /// <summary>Grades of earlier versions the student replaced or withdrew, oldest first.</summary>
    public IReadOnlyList<int> EarlierGrades { get; init; } = [];
}
/// <summary>Points earned for one rubric criterion as a percentage, over every assignment that used it.</summary>
public sealed record StudentCriterionResult(string Criterion, double Percent, double ClassPercent, int Assignments);
/// <summary>The summary box: saved text, or a new AI draft that is not saved yet.</summary>
public sealed record StudentSummaryPanel(string Text, DateTime? SavedAt = null, bool IsDraft = false, string? Error = null);
public sealed record AnalyticsGradeSheet(IReadOnlyList<AnalyticsAssignmentAverage> Assignments, IReadOnlyList<AnalyticsGradeSheetRow> Rows);
/// <summary>One cell per assignment: a grade, a status, or null when the assignment is not expected from the student.</summary>
public sealed record AnalyticsGradeSheetRow(AnalyticsStudentRow Student, IReadOnlyList<(StudentAssignmentState State, int? Grade)?> Cells);
public sealed record StudentAnalyticsArea(string Name, int WithIssues);
public sealed record StudentRecurringIssue(string Category, IReadOnlyList<string> Assignments);

public sealed record StudentAnalyticsViewModel(int? CourseId, string? CourseName, AnalyticsStudentRow Student, double? ClassAverage,
    IReadOnlyList<StudentAnalyticsAssignment> Assignments, int Analyzed, int FullyAnalyzed,
    IReadOnlyList<StudentAnalyticsArea> Areas, IReadOnlyList<StudentRecurringIssue> RecurringIssues)
{
    /// <summary>Weakest criterion first.</summary>
    public IReadOnlyList<StudentCriterionResult> Criteria { get; init; } = [];
    public StudentSummaryPanel Summary { get; init; } = new("");

    /// <summary>A clean area only counts as a strength when every analysis finished, because a partial one may have skipped it.</summary>
    public IEnumerable<StudentAnalyticsArea> Strengths =>
        Areas.Where(area => area.WithIssues == 0 && FullyAnalyzed > 0 && FullyAnalyzed == Analyzed);
    public IEnumerable<StudentAnalyticsArea> Weaknesses =>
        Areas.Where(area => area.WithIssues > 0).OrderByDescending(area => area.WithIssues);
}

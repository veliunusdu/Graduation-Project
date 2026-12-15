namespace HomeworkPlatform.Web.Models;

public sealed record AnalyticsCourse(int Id, string Name);
public sealed record AnalyticsCourseTotals(int CourseId, string CourseName, int Submissions, int Completed, int Partial);
public sealed record AnalyticsIssue(string Category, string Severity, int Count);

public sealed record TeacherAnalyticsViewModel(int? CourseId, IReadOnlyList<AnalyticsCourse> CourseOptions,
    IReadOnlyList<AnalyticsCourseTotals> Courses, IReadOnlyList<AnalyticsIssue> CommonIssues)
{
    public int Submissions => Courses.Sum(course => course.Submissions);
    public int Completed => Courses.Sum(course => course.Completed);
    public int Partial => Courses.Sum(course => course.Partial);
}

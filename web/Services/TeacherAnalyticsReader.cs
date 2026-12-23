using System.Globalization;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models;
using HomeworkPlatform.Web.Models.Domain;
using Microsoft.EntityFrameworkCore;
namespace HomeworkPlatform.Web.Services;

/// <summary>Class and student analytics, limited to the courses a teacher owns.</summary>
public class TeacherAnalyticsReader(ApplicationDbContext database)
{
    // A student needs attention when at least one of these rules applies.
    private const double LowAverage = 50;
    private const int OverdueMissingLimit = 2;
    private const double GradeDrop = 15;

    private static readonly (string Label, double From, double Below)[] Bands =
        [("0–49", 0, 50), ("50–69", 50, 70), ("70–84", 70, 85), ("85–100", 85, double.MaxValue)];

    // Finding categories come from the analysis contract; "other" has no area of its own.
    private static readonly (string Name, string[] Categories)[] Areas =
    [
        ("Meeting requirements", ["requirements"]),
        ("Code structure and readability", ["readability", "architecture", "separation_of_concerns", "duplication"]),
        ("Error handling and validation", ["error_handling", "validation"]),
        ("Security and data handling", ["authentication_authorization", "credentials", "sql_injection", "sensitive_data_exposure", "file_handling", "database_usage"])
    ];

    private sealed record Enrollment(int CourseId, string StudentId, string Name, string Email, DateTime EnrolledAt);
    private sealed record Work(int AssignmentId, int CourseId, string Title, string CourseName, DateTime? DueDate);
    private sealed record Delivery(int Id, int AssignmentId, string StudentId, DateTime CreatedAt, DateTime? ReviewedAt, int? Grade, List<RubricScore> RubricScores)
    {
        /// <summary>When the student first handed in graded work, so improving it after the due date does not count as late.</summary>
        public DateTime FirstSubmittedAt { get; init; } = CreatedAt;
    }
    private sealed record ClassData(List<Enrollment> Enrollments, List<Work> Assignments, Dictionary<(int, string), Delivery> Deliveries)
    {
        public IEnumerable<Delivery> For(Work work) => Enrollments.Where(e => e.CourseId == work.CourseId)
            .Select(e => Deliveries.GetValueOrDefault((work.AssignmentId, e.StudentId))).OfType<Delivery>();
        public IEnumerable<int> Grades => Assignments.SelectMany(For).Select(d => d.Grade).OfType<int>();
        public IEnumerable<IGrouping<string, Enrollment>> Students => Enrollments.GroupBy(e => e.StudentId);
    }

    public async Task<TeacherAnalyticsViewModel?> OverviewAsync(string teacherId, int? courseId, CancellationToken ct)
    {
        var options = await CourseOptionsAsync(teacherId, ct);
        if (courseId.HasValue && options.All(course => course.Id != courseId)) return null;

        var submissions = Submissions(teacherId, courseId);
        var counts = await submissions.GroupBy(submission => submission.Assignment.CourseId)
            .Select(group => new { CourseId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.CourseId, row => row.Count, ct);
        var reportable = Reportable(submissions);
        var analyzed = await reportable.GroupBy(analysis => analysis.Submission.Assignment.CourseId)
            .Select(group => new
            {
                CourseId = group.Key,
                Completed = group.Count(analysis => analysis.Status == AnalysisStatus.Completed),
                Partial = group.Count(analysis => analysis.Status == AnalysisStatus.Partial)
            }).ToDictionaryAsync(row => row.CourseId, ct);
        var issues = await database.AIAnalysisFindings.AsNoTracking()
            .Where(finding => reportable.Any(analysis => analysis.Id == finding.AIAnalysisId))
            .GroupBy(finding => new { finding.Category, finding.Severity })
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key.Category).ThenBy(group => group.Key.Severity)
            .Select(group => new AnalyticsIssue(group.Key.Category, group.Key.Severity, group.Count(),
                group.Select(finding => finding.Analysis.Submission.StudentId).Distinct().Count()))
            .Take(10).ToListAsync(ct);
        var courses = options.Where(course => !courseId.HasValue || course.Id == courseId.Value)
            .Select(course =>
            {
                var results = analyzed.GetValueOrDefault(course.Id);
                return new AnalyticsCourseTotals(course.Id, course.Name, counts.GetValueOrDefault(course.Id),
                    results?.Completed ?? 0, results?.Partial ?? 0);
            }).ToList();

        var data = await ReadClassAsync(teacherId, courseId, ct);
        var students = data.Students.Select(student => Summarize(data, student))
            .OrderByDescending(student => student.AttentionReasons.Count)
            .ThenBy(student => student.NeedsAttention ? student.Average ?? double.MaxValue : 0)
            .ThenBy(student => student.Name).ThenBy(student => student.Email).ToList();
        return new(courseId, options, courses, issues)
        {
            AverageGrade = Average(data.Grades),
            AwaitingReview = await submissions.CountAsync(submission => submission.ReviewedAt == null, ct),
            Students = students,
            GradeBands = Bands.Select(band => new AnalyticsGradeBand(band.Label,
                students.Count(student => student.Average >= band.From && student.Average < band.Below))).ToList(),
            Assignments = data.Assignments.Select(work =>
            {
                var delivered = data.For(work).ToList();
                var grades = delivered.Select(d => d.Grade).OfType<int>().ToList();
                return new AnalyticsAssignmentAverage(work.AssignmentId, work.Title, work.CourseName, grades.Count, delivered.Count,
                    data.Enrollments.Count(e => IsAssigned(data, work, e)), Average(grades));
            }).ToList()
        };
    }

    public async Task<StudentAnalyticsViewModel?> StudentAsync(string teacherId, string studentId, int? courseId, CancellationToken ct)
    {
        var data = await ReadClassAsync(teacherId, courseId, ct);
        var student = data.Students.SingleOrDefault(group => group.Key == studentId);
        if (student == null) return null;

        var courses = OwnedCourses(teacherId, courseId);
        var earlier = await database.SubmissionVersions.AsNoTracking()
            .Where(version => version.StudentId == studentId && version.TeacherGrade != null
                && courses.Any(course => course.Id == version.Assignment.CourseId))
            .OrderBy(version => version.ReviewedAt)
            .Select(version => new { version.AssignmentId, Grade = version.TeacherGrade!.Value }).ToListAsync(ct);
        var assignments = AssignedTo(data, student).Select(work =>
        {
            var delivery = data.Deliveries.GetValueOrDefault((work.AssignmentId, studentId));
            return new StudentAnalyticsAssignment(work.AssignmentId, work.Title, work.CourseName, work.DueDate, delivery?.Id,
                delivery?.CreatedAt, delivery != null && IsLate(work, delivery), State(work, delivery), delivery?.Grade,
                Average(data.For(work).Select(d => d.Grade).OfType<int>()))
            {
                EarlierGrades = earlier.Where(version => version.AssignmentId == work.AssignmentId).Select(version => version.Grade).ToList()
            };
        }).ToList();

        var analyses = await Reportable(Submissions(teacherId, courseId).Where(submission => submission.StudentId == studentId))
            .Select(analysis => new
            {
                analysis.Submission.AssignmentId, analysis.Status,
                Categories = analysis.Findings.Where(finding => finding.Severity != "info").Select(finding => finding.Category).ToList()
            }).ToListAsync(ct);
        var areas = Areas.Select(area => new StudentAnalyticsArea(area.Name,
            analyses.Count(analysis => analysis.Categories.Any(category => area.Categories.Contains(category))))).ToList();
        var titles = assignments.Select((assignment, index) => (assignment.AssignmentId, assignment.Title, index)).ToList();
        var recurring = analyses.SelectMany(analysis => analysis.Categories.Distinct().Select(category => (category, analysis.AssignmentId)))
            .GroupBy(issue => issue.category).Where(group => group.Count() > 1)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new StudentRecurringIssue(group.Key, titles
                .Where(title => group.Any(issue => issue.AssignmentId == title.AssignmentId))
                .OrderBy(title => title.index).Select(title => title.Title).ToList())).ToList();
        var courseName = courseId.HasValue
            ? await database.Courses.Where(course => course.Id == courseId).Select(course => course.Name).SingleAsync(ct) : null;

        return new(courseId, courseName, Summarize(data, student), Average(data.Grades), assignments, analyses.Count,
            analyses.Count(analysis => analysis.Status == AnalysisStatus.Completed), areas, recurring) { Criteria = Criteria(data, studentId) };
    }

    public async Task<AnalyticsGradeSheet?> GradeSheetAsync(string teacherId, int? courseId, CancellationToken ct)
    {
        var overview = await OverviewAsync(teacherId, courseId, ct);
        if (overview == null) return null;
        var data = await ReadClassAsync(teacherId, courseId, ct);
        var enrollments = data.Students.ToDictionary(student => student.Key);
        return new(overview.Assignments, overview.Students.Where(row => enrollments.ContainsKey(row.StudentId)).Select(row =>
        {
            var assigned = AssignedTo(data, enrollments[row.StudentId]).ToHashSet();
            return new AnalyticsGradeSheetRow(row, overview.Assignments.Select(column =>
            {
                var work = assigned.SingleOrDefault(item => item.AssignmentId == column.AssignmentId);
                if (work == null) return ((StudentAssignmentState, int?)?)null;
                var delivery = data.Deliveries.GetValueOrDefault((work.AssignmentId, row.StudentId));
                return (State(work, delivery), delivery?.Grade);
            }).ToList());
        }).ToList());
    }

    // Criteria with the same name are the same topic, whichever assignment they appear in.
    private static List<StudentCriterionResult> Criteria(ClassData data, string studentId)
    {
        var scores = data.Assignments.SelectMany(data.For)
            .SelectMany(delivery => delivery.RubricScores.Select(score => (delivery.StudentId, Score: score)))
            .GroupBy(item => item.Score.Criterion.Trim(), StringComparer.OrdinalIgnoreCase);
        return scores.Select(group => (group.Key, Own: group.Where(item => item.StudentId == studentId).Select(item => item.Score).ToList(),
                Class: group.Select(item => item.Score).ToList()))
            .Where(item => item.Own.Count > 0)
            .Select(item => new StudentCriterionResult(item.Key, Percent(item.Own), Percent(item.Class), item.Own.Count))
            .OrderBy(result => result.Percent).ThenBy(result => result.Criterion).ToList();

        static double Percent(List<RubricScore> scores) => 100.0 * scores.Sum(score => score.Points) / scores.Sum(score => score.MaxPoints);
    }

    private IQueryable<Course> OwnedCourses(string teacherId, int? courseId) => database.Courses.AsNoTracking()
        .Where(course => course.TeacherId == teacherId && (courseId == null || course.Id == courseId));

    private Task<List<AnalyticsCourse>> CourseOptionsAsync(string teacherId, CancellationToken ct) =>
        OwnedCourses(teacherId, null).OrderBy(course => course.Name).ThenBy(course => course.Id)
            .Select(course => new AnalyticsCourse(course.Id, course.Name)).ToListAsync(ct);

    private IQueryable<Submission> Submissions(string teacherId, int? courseId)
    {
        var courses = OwnedCourses(teacherId, courseId);
        return database.Submissions.AsNoTracking()
            .Where(submission => courses.Any(course => course.Id == submission.Assignment.CourseId));
    }

    // Only the newest analysis of a submission's current version counts, and only when it produced a result.
    private IQueryable<AIAnalysis> Reportable(IQueryable<Submission> submissions) =>
        from analysis in database.AIAnalyses.AsNoTracking()
        join submission in submissions on analysis.SubmissionId equals submission.Id
        where analysis.SubmissionVersion == submission.UpdatedAt &&
            !database.AIAnalyses.Any(newer => newer.SubmissionId == analysis.SubmissionId
                && newer.SubmissionVersion == analysis.SubmissionVersion && newer.Id > analysis.Id) &&
            (analysis.Status == AnalysisStatus.Completed || analysis.Status == AnalysisStatus.Partial)
        select analysis;

    private async Task<ClassData> ReadClassAsync(string teacherId, int? courseId, CancellationToken ct)
    {
        var courses = OwnedCourses(teacherId, courseId);
        var enrollments = await (from enrollment in database.StudentCourses.AsNoTracking()
            join student in database.Users.AsNoTracking() on enrollment.StudentId equals student.Id
            where courses.Any(course => course.Id == enrollment.CourseId)
            select new Enrollment(enrollment.CourseId, student.Id,
                ((student.FirstName ?? "") + " " + (student.LastName ?? "")).Trim(), student.Email ?? "", enrollment.EnrolledAt)).ToListAsync(ct);
        // Due date order (creation date without one) is the timeline used by the charts and by "latest grade".
        var assignments = await database.Assignments.AsNoTracking()
            .Where(assignment => courses.Any(course => course.Id == assignment.CourseId))
            .OrderBy(assignment => assignment.DueDate ?? assignment.CreatedAt).ThenBy(assignment => assignment.Id)
            .Select(assignment => new Work(assignment.Id, assignment.CourseId, assignment.Title, assignment.Course.Name, assignment.DueDate))
            .ToListAsync(ct);
        var deliveries = await Submissions(teacherId, courseId)
            .Select(s => new Delivery(s.Id, s.AssignmentId, s.StudentId, s.CreatedAt, s.ReviewedAt, s.TeacherGrade, s.RubricScores)).ToListAsync(ct);
        var firstVersions = await database.SubmissionVersions.AsNoTracking()
            .Where(version => courses.Any(course => course.Id == version.Assignment.CourseId))
            .GroupBy(version => new { version.AssignmentId, version.StudentId })
            .Select(group => new { group.Key.AssignmentId, group.Key.StudentId, SubmittedAt = group.Min(version => version.SubmittedAt) })
            .ToDictionaryAsync(version => (version.AssignmentId, version.StudentId), version => version.SubmittedAt, ct);
        return new(enrollments, assignments, deliveries.ToDictionary(d => (d.AssignmentId, d.StudentId),
            d => firstVersions.TryGetValue((d.AssignmentId, d.StudentId), out var first) && first < d.CreatedAt ? d with { FirstSubmittedAt = first } : d));
    }

    private static IEnumerable<Work> AssignedTo(ClassData data, IGrouping<string, Enrollment> student) =>
        data.Assignments.Where(work => student.Any(enrollment => IsAssigned(data, work, enrollment)));

    // Work that was already past due when the student joined is not expected from them, but it counts if they submitted it.
    private static bool IsAssigned(ClassData data, Work work, Enrollment enrollment) => enrollment.CourseId == work.CourseId
        && (!(work.DueDate?.Date < enrollment.EnrolledAt.Date) || data.Deliveries.ContainsKey((work.AssignmentId, enrollment.StudentId)));

    private static AnalyticsStudentRow Summarize(ClassData data, IGrouping<string, Enrollment> student)
    {
        var assigned = AssignedTo(data, student).ToList();
        var delivered = assigned.Select(work => (Work: work, Delivery: data.Deliveries.GetValueOrDefault((work.AssignmentId, student.Key))))
            .ToList();
        var grades = delivered.Select(item => item.Delivery?.Grade).OfType<int>().ToList();
        var average = Average(grades);
        var latest = grades.Count > 0 ? grades[^1] : (int?)null;
        var earlier = Average(grades.SkipLast(1));
        var overdue = delivered.Count(item => item.Delivery == null && IsOverdue(item.Work));

        var reasons = new List<string>();
        if (average < LowAverage) reasons.Add($"Average grade is below {LowAverage}");
        if (overdue >= OverdueMissingLimit) reasons.Add($"{overdue} overdue assignments not submitted");
        if (earlier - latest >= GradeDrop)
            reasons.Add(string.Create(CultureInfo.InvariantCulture, $"Latest grade ({latest}) is {earlier - latest:0.#} points below the earlier average"));

        var person = student.First();
        return new(student.Key, person.Name.Length > 0 ? person.Name : person.Email, person.Email, assigned.Count,
            delivered.Count(item => item.Delivery != null),
            delivered.Count(item => item.Delivery != null && IsLate(item.Work, item.Delivery)),
            overdue, grades.Count, average, latest, earlier, reasons);
    }

    private static double? Average(IEnumerable<int> grades) => grades.Select(grade => (double?)grade).Average();
    private static StudentAssignmentState State(Work work, Delivery? delivery) =>
        delivery?.ReviewedAt != null ? StudentAssignmentState.Graded
        : delivery != null ? StudentAssignmentState.AwaitingReview
        : IsOverdue(work) ? StudentAssignmentState.Overdue : StudentAssignmentState.NotSubmitted;
    private static bool IsOverdue(Work work) => work.DueDate?.Date < DateTime.UtcNow.Date;
    private static bool IsLate(Work work, Delivery delivery) => delivery.FirstSubmittedAt.Date > work.DueDate?.Date;
}

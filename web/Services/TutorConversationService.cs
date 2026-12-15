using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models;
using HomeworkPlatform.Web.Models.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomeworkPlatform.Web.Services;

public sealed record TutorHistoryTurn(string Question, string Answer);

public sealed record TutorStoredCitation(
    string SourceType,
    int? MaterialId,
    int? OriginCourseId,
    int? PageNumber,
    string? Title,
    string? Url,
    DateTimeOffset? RetrievedAt);

public enum TutorTurnSaveOutcome
{
    Saved,
    DuplicateSubmission,
    SequenceConflict
}

public class TutorConversationService(ApplicationDbContext database)
{
    public const int MaxHistoryPairs = 3;
    public const int MaxHistoryUtf8Bytes = 3000;
    public const int MaxFollowUpContextChars = 400;
    private const int MinTruncatedPairBytes = 8;

    private static readonly JsonSerializerOptions CitationJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly Regex[] ExplicitFollowUpPatterns =
    [
        new(@"\b(ilk|birinci|ikinci|ucuncu|dorduncu|besinci|son|onceki|yukaridaki|bahsettigin|soyledigin|anlattigin|verdigin|bu)\s+(yontem|adim|tur|ornek|madde|kisim|bolum|kavram|secenek|formul|kural|yaklasim|durum|fark|nokta|cevap|yanit|aciklama)[a-z]*\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)),
        new(@"\b(bunu|bununla|bunlari|bunlarin|sunu|sunlari|az once|onceki|yukarida|yukaridaki|bahsettigin|soyledigin|anlattigin|dedigin|verdigin|devamini|devam et)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)),
        new(@"\b(biraz daha|daha fazla|ornekler misin|ornekle acikla|ornekle anlat|tekrar acikla|tekrar anlat)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)),
        new(@"\b(first|second|third|fourth|last|previous|above|earlier|that|this)\s+(method|step|type|example|point|part|option|approach|item|formula|rule|explanation|answer)s?\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)),
        new(@"\b(explain|elaborate|clarify|expand)\s+(it|that|this|further|more)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)),
        new(@"\b(what you mentioned|you just mentioned|from earlier|another example|more examples?)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))
    ];

    private IQueryable<TutorTurn> ScopedTurns(string studentId, int courseId, int? assignmentId)
    {
        var query = database.TutorTurns.Where(t => t.StudentId == studentId && t.CourseId == courseId);
        return assignmentId.HasValue
            ? query.Where(t => t.AssignmentId == assignmentId.Value)
            : query.Where(t => t.AssignmentId == null);
    }

    public Task<List<TutorTurn>> GetTurnsAsync(string studentId, int courseId, int? assignmentId, CancellationToken ct) =>
        ScopedTurns(studentId, courseId, assignmentId)
            .AsNoTracking()
            .OrderBy(t => t.Sequence)
            .ToListAsync(ct);

    public Task<int> GetTurnCountAsync(string studentId, int courseId, int? assignmentId, CancellationToken ct) =>
        ScopedTurns(studentId, courseId, assignmentId).CountAsync(ct);

    public Task<bool> HasSubmissionAsync(string studentId, int courseId, int? assignmentId, string submissionId, CancellationToken ct) =>
        ScopedTurns(studentId, courseId, assignmentId)
            .AnyAsync(t => t.SubmissionId == submissionId, ct);

    public async Task<TutorTurnSaveOutcome> TrySaveTurnAsync(TutorTurn turn, CancellationToken ct)
    {
        database.TutorTurns.Add(turn);
        try
        {
            await database.SaveChangesAsync(ct);
            return TutorTurnSaveOutcome.Saved;
        }
        catch (DbUpdateException ex) when (IsSqliteConstraintViolation(ex))
        {
            database.Entry(turn).State = EntityState.Detached;
            if (await HasSubmissionAsync(turn.StudentId, turn.CourseId, turn.AssignmentId, turn.SubmissionId, ct))
                return TutorTurnSaveOutcome.DuplicateSubmission;
            return TutorTurnSaveOutcome.SequenceConflict;
        }
    }

    public async Task<TutorConversationViewModel> BuildConversationViewModelAsync(
        string studentId,
        Course course,
        Assignment? assignment,
        string? noticeMessage,
        string? draftQuestion,
        CancellationToken ct)
    {
        var turns = await GetTurnsAsync(studentId, course.Id, assignment?.Id, ct);
        var parsedByTurn = turns.Select(t => (Turn: t, Citations: DeserializeCitations(t.CitationsJson))).ToList();

        var courseMaterialIds = parsedByTurn
            .SelectMany(x => x.Citations)
            .Where(c => c.SourceType == "course" && c.MaterialId is > 0)
            .Select(c => c.MaterialId!.Value)
            .Distinct()
            .ToArray();

        var sharedMaterialIds = course.AllowSharedMaterialSearch
            ? parsedByTurn
                .SelectMany(x => x.Citations)
                .Where(c => c.SourceType == "shared" && c.MaterialId is > 0)
                .Select(c => c.MaterialId!.Value)
                .Distinct()
                .ToArray()
            : [];

        var allowedCourseMaterials = courseMaterialIds.Length == 0
            ? new Dictionary<int, string>()
            : await database.CourseMaterials.AsNoTracking()
                .Where(m => m.CourseId == course.Id && m.Status == MaterialStatus.Ready && courseMaterialIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, m => m.OriginalFileName, ct);

        var allowedSharedMaterials = sharedMaterialIds.Length == 0
            ? new Dictionary<int, SharedMaterialInfo>()
            : await database.CourseMaterials.AsNoTracking()
                .Where(m => sharedMaterialIds.Contains(m.Id)
                    && m.IsShared
                    && m.Status == MaterialStatus.Ready
                    && m.Course.IsActive
                    && m.CourseId != course.Id
                    && m.Course.EducationLevel == course.EducationLevel
                    && m.Course.GradeLevel == course.GradeLevel)
                .Select(m => new SharedMaterialInfo(m.Id, m.CourseId, m.Course.Name, m.OriginalFileName))
                .ToDictionaryAsync(m => m.Id, ct);

        var turnViews = new List<TutorTurnViewModel>(parsedByTurn.Count);
        foreach (var (turn, storedCitations) in parsedByTurn)
        {
            var resolved = new List<TutorCitationViewModel>(storedCitations.Count);
            foreach (var citation in storedCitations)
            {
                if (citation.SourceType == "course")
                {
                    if (citation.MaterialId is int materialId && allowedCourseMaterials.TryGetValue(materialId, out var fileName))
                    {
                        resolved.Add(new TutorCitationViewModel(
                            "course",
                            fileName,
                            citation.PageNumber,
                            materialId,
                            null,
                            null,
                            null));
                    }
                }
                else if (citation.SourceType == "shared")
                {
                    if (citation.MaterialId is int sharedId
                        && allowedSharedMaterials.TryGetValue(sharedId, out var shared)
                        && (!citation.OriginCourseId.HasValue || citation.OriginCourseId.Value == shared.CourseId))
                    {
                        resolved.Add(new TutorCitationViewModel(
                            "shared",
                            shared.FileName,
                            citation.PageNumber,
                            null,
                            shared.CourseName,
                            null,
                            null));
                    }
                }
                else if (citation.SourceType == "web")
                {
                    if (!string.IsNullOrWhiteSpace(citation.Title)
                        && citation.Url is not null
                        && IsSafeWebUrl(citation.Url))
                    {
                        resolved.Add(new TutorCitationViewModel(
                            "web",
                            citation.Title,
                            null,
                            null,
                            null,
                            citation.Url,
                            citation.RetrievedAt));
                    }
                }
            }

            turnViews.Add(new TutorTurnViewModel(
                turn.Sequence,
                turn.Question,
                turn.Explanation,
                turn.NextStep,
                turn.Status,
                turn.CreatedAtUtc,
                resolved));
        }

        return new TutorConversationViewModel(
            course.Id,
            course.Name,
            assignment?.Id,
            assignment?.Title,
            turnViews,
            noticeMessage,
            draftQuestion);
    }

    public static List<TutorHistoryTurn> BuildHistory(IReadOnlyList<TutorTurn> chronologicalTurns)
    {
        if (chronologicalTurns.Count == 0) return [];

        var startIndex = Math.Max(0, chronologicalTurns.Count - MaxHistoryPairs);
        var selectedReverse = new List<TutorHistoryTurn>(MaxHistoryPairs);
        var remainingBytes = MaxHistoryUtf8Bytes;

        for (var i = chronologicalTurns.Count - 1; i >= startIndex && remainingBytes >= MinTruncatedPairBytes; i--)
        {
            var question = chronologicalTurns[i].Question.Trim();
            var answer = chronologicalTurns[i].Explanation.Trim();
            if (string.IsNullOrEmpty(question) || string.IsNullOrEmpty(answer))
                continue;

            var qBytes = Encoding.UTF8.GetByteCount(question);
            var aBytes = Encoding.UTF8.GetByteCount(answer);
            if (qBytes + aBytes <= remainingBytes)
            {
                selectedReverse.Add(new TutorHistoryTurn(question, answer));
                remainingBytes -= qBytes + aBytes;
                continue;
            }

            var answerTarget = Math.Min(aBytes, remainingBytes / 2);
            var questionBudget = Math.Min(qBytes, remainingBytes - answerTarget);
            var answerBudget = remainingBytes - questionBudget;

            var truncatedQuestion = TruncateUtf8(question, questionBudget).Trim();
            var truncatedAnswer = TruncateUtf8(answer, answerBudget).Trim();
            if (!string.IsNullOrEmpty(truncatedQuestion) && !string.IsNullOrEmpty(truncatedAnswer))
            {
                selectedReverse.Add(new TutorHistoryTurn(truncatedQuestion, truncatedAnswer));
            }
            break;
        }

        selectedReverse.Reverse();
        return selectedReverse;
    }

    public static bool IsExplicitFollowUpQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return false;
        var normalized = NormalizeForMatch(question);
        foreach (var pattern in ExplicitFollowUpPatterns)
        {
            if (pattern.IsMatch(normalized))
                return true;
        }
        return false;
    }

    public static string BuildBaseRetrievalQuestion(string question, Assignment? assignment)
    {
        if (assignment == null) return question;
        var userQuestion = TruncateChars(question, 1800);
        var description = TruncateChars(assignment.Description, 1800);
        return $"{userQuestion}\n\nAssignment title: {assignment.Title}\nAssignment requirements: {description}";
    }

    public static string BuildMaterialRetrievalQuestion(string question, Assignment? assignment, string? previousStudentQuestion)
    {
        if (string.IsNullOrWhiteSpace(previousStudentQuestion) || !IsExplicitFollowUpQuestion(question))
            return BuildBaseRetrievalQuestion(question, assignment);

        var prior = TruncateChars(previousStudentQuestion.Trim(), MaxFollowUpContextChars);
        if (assignment == null)
        {
            var userQuestion = TruncateChars(question, 3400);
            return $"{userQuestion}\n\nPrevious question: {prior}";
        }

        var assignmentQuestion = TruncateChars(question, 1500);
        var title = TruncateChars(assignment.Title, 200);
        var description = TruncateChars(assignment.Description, 1700);
        return $"{assignmentQuestion}\n\nPrevious question: {prior}\n\nAssignment title: {title}\nAssignment requirements: {description}";
    }

    public static string SerializeCitations(IReadOnlyList<TutorStoredCitation> citations) =>
        JsonSerializer.Serialize(citations, CitationJsonOptions);

    public static List<TutorStoredCitation> DeserializeCitations(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<TutorStoredCitation>>(json, CitationJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static bool IsSafeWebUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && !string.IsNullOrWhiteSpace(uri.Host)
        && string.IsNullOrEmpty(uri.UserInfo);

    public static string TruncateUtf8(string value, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(value)) return "";
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;

        var builder = new StringBuilder();
        var usedBytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (usedBytes + runeBytes > maxBytes)
                break;
            builder.Append(rune.ToString());
            usedBytes += runeBytes;
        }
        return builder.ToString();
    }

    private static string TruncateChars(string value, int maxChars)
    {
        if (maxChars <= 0 || string.IsNullOrEmpty(value)) return "";
        if (value.Length <= maxChars) return value;
        var length = maxChars;
        if (char.IsHighSurrogate(value[length - 1]))
            length--;
        return length > 0 ? value[..length] : "";
    }

    private static string NormalizeForMatch(string value)
    {
        var nfkc = value.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(nfkc.Length);
        foreach (var ch in nfkc)
        {
            switch (ch)
            {
                case 'İ' or 'I' or 'ı' or 'i':
                    builder.Append('i');
                    break;
                case 'Ğ' or 'ğ':
                    builder.Append('g');
                    break;
                case 'Ü' or 'ü':
                    builder.Append('u');
                    break;
                case 'Ş' or 'ş':
                    builder.Append('s');
                    break;
                case 'Ö' or 'ö':
                    builder.Append('o');
                    break;
                case 'Ç' or 'ç':
                    builder.Append('c');
                    break;
                case '\u0307':
                    break;
                default:
                    builder.Append(char.ToLowerInvariant(ch));
                    break;
            }
        }
        return builder.ToString();
    }

    private static bool IsSqliteConstraintViolation(DbUpdateException exception) =>
        exception.InnerException is SqliteException { SqliteErrorCode: 19 };

    private sealed record SharedMaterialInfo(int Id, int CourseId, string CourseName, string FileName);
}

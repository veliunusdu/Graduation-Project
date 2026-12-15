using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Security;
using HomeworkPlatform.Web.Services.AI;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
namespace HomeworkPlatform.Web.Controllers;
[Authorize(Roles = AppRoles.Student)]
public class StudentCoursesController(ApplicationDbContext database, AIServiceClient ai, IOptions<AIServiceOptions> options, HomeworkPlatform.Web.Services.StudentPanelReader panel) : Controller
{
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    private IQueryable<Course> Enrolled => database.Courses.Where(c => c.IsActive &&
        database.StudentCourses.Any(e => e.CourseId == c.Id && e.StudentId == UserId));
    [HttpGet] public async Task<IActionResult> Index() => View(await panel.Courses(UserId));
    [HttpGet] public async Task<IActionResult> Details([FromRoute] int id)
    {
        var course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id);
        if (course == null) return NotFound();
        var card = (await panel.Courses(UserId)).SingleOrDefault(c => c.Course.Id == id);
        if (card == null) return NotFound();
        var materials = await database.CourseMaterials.AsNoTracking().Where(m => m.CourseId == id).OrderBy(m => m.OriginalFileName).ToListAsync();
        return View(new HomeworkPlatform.Web.Models.StudentCourseDetailViewModel(card, materials, (await panel.Assignments(UserId)).Where(a => a.Assignment.CourseId == id).ToList()));
    }

    private IActionResult AIUnavailable(int courseId, string message, int status = 502)
    {
        Response.StatusCode = status;
        ViewData["AIMessage"] = message;
        return View("AIUnavailable", courseId);
    }

    public record SourceRequest(string Question, int CourseId, int TopK);
    public record SourceMetadata(int CourseId, int MaterialId, int PageNumber, string ChunkId);
    public record SourceHit(string Text, double Score, SourceMetadata? Metadata);
    public record SourceResponse(int CourseId, List<SourceHit>? Results);
    public record CourseSource(string FileName, int PageNumber, string Text)
    {
        public int MaterialId { get; init; }
        public string ChunkId { get; init; } = "";
        public double Similarity { get; init; }
        public string SourceType { get; init; } = "course";
        public string? Url { get; init; }
        public DateTimeOffset? RetrievedAt { get; init; }
        public string? OriginCourseName { get; init; }
    }
    public record SharedMaterialAccess(int Id, int CourseId, string CourseName, string FileName);
    public record SharedSourceRequest(string Question, int CourseId, string EducationLevel, int GradeLevel, List<int> MaterialIds, int TopK);
    public record WebSearchRequest(string Query);
    public record WebSearchHit(string SourceType, string Title, string Url, string Text, double Score, DateTimeOffset RetrievedAt);
    public record WebSearchResponse(List<WebSearchHit>? Results);
    public record TutorSource(string SourceId, string Text, string SourceType, string? Title, string? Url);
    public record TutorContext(int CourseId, string EducationLevel, int GradeLevel);
    public record TutorAssignmentContext(int AssignmentId, string Title, string Description);
    public record TutorHistoryMessage(string Role, string Content);
    public record TutorRequest(string Question, TutorContext Context, List<TutorSource> Sources,
        TutorAssignmentContext? Assignment, List<TutorHistoryMessage> ConversationHistory);
    public record TutorResponse(string Status, string Explanation, string NextStep, List<string>? Citations);
    public record TutorPage(IReadOnlyList<AIMessage> History, TutorResponse? Reply);

    private IQueryable<AIConversation> Conversations(int courseId, int? assignmentId) =>
        database.AIConversations.Where(c => c.StudentId == UserId && c.CourseId == courseId &&
            c.AssignmentId == assignmentId);

    private IQueryable<AIMessage> RecentMessages(int conversationId) =>
        database.AIMessages.AsNoTracking().Where(m => m.AIConversationId == conversationId)
            .OrderByDescending(m => m.Turn).ThenByDescending(m => m.IsAssistant);

    [HttpGet]
    public async Task<IActionResult> TutorHistory([FromRoute] int id, int? assignmentId, CancellationToken ct)
    {
        var course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (course == null || (assignmentId.HasValue &&
            !await database.Assignments.AnyAsync(a => a.Id == assignmentId && a.CourseId == id, ct)))
            return NotFound();

        var conversation = await Conversations(id, assignmentId).AsNoTracking().SingleOrDefaultAsync(ct);
        var history = conversation == null ? [] : await RecentMessages(conversation.Id).Take(40).ToListAsync(ct);
        history.Reverse();
        ViewData["CourseId"] = id;
        ViewData["CourseName"] = course.Name;
        ViewData["AssignmentId"] = assignmentId;
        ViewData["TutorTurn"] = conversation?.TurnCount ?? 0;
        return View("Tutor", new TutorPage(history, null));
    }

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

    private static bool IsExplicitFollowUpQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return false;
        var normalized = NormalizeForFollowUpMatch(question);
        foreach (var pattern in ExplicitFollowUpPatterns)
            if (pattern.IsMatch(normalized)) return true;
        return false;
    }

    private static string NormalizeForFollowUpMatch(string value)
    {
        var nfkc = value.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(nfkc.Length);
        foreach (var ch in nfkc)
        {
            switch (ch)
            {
                case 'İ' or 'I' or 'ı' or 'i': builder.Append('i'); break;
                case 'Ğ' or 'ğ': builder.Append('g'); break;
                case 'Ü' or 'ü': builder.Append('u'); break;
                case 'Ş' or 'ş': builder.Append('s'); break;
                case 'Ö' or 'ö': builder.Append('o'); break;
                case 'Ç' or 'ç': builder.Append('c'); break;
                case '\u0307': break;
                default: builder.Append(char.ToLowerInvariant(ch)); break;
            }
        }
        return builder.ToString();
    }

    private static string TruncateChars(string value, int maxChars)
    {
        if (maxChars <= 0 || string.IsNullOrEmpty(value)) return "";
        if (value.Length <= maxChars) return value;
        var length = char.IsHighSurrogate(value[maxChars - 1]) ? maxChars - 1 : maxChars;
        return length > 0 ? value[..length] : "";
    }

    private static string BuildRetrievalQuestion(string question, Assignment? assignment)
    {
        if (assignment == null) return question;
        var userQuestion = TruncateChars(question, 1800);
        var description = TruncateChars(assignment.Description, 1800);
        return $"{userQuestion}\n\nAssignment title: {assignment.Title}\nAssignment requirements: {description}";
    }

    private static string BuildMaterialRetrievalQuestion(string question, Assignment? assignment, string? previousStudentQuestion)
    {
        if (string.IsNullOrWhiteSpace(previousStudentQuestion) || !IsExplicitFollowUpQuestion(question))
            return BuildRetrievalQuestion(question, assignment);

        var prior = TruncateChars(previousStudentQuestion.Trim(), 400);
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

    private static bool IsSafeWebUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && !string.IsNullOrWhiteSpace(uri.Host)
        && string.IsNullOrEmpty(uri.UserInfo);

    [HttpPost]
    public async Task<IActionResult> SearchSources([FromRoute] int id, string? question, CancellationToken ct,
        bool tutor = false, int? assignmentId = null, int? tutorTurn = null)
    {
        var course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (course == null) return NotFound();
        ViewData["CourseId"] = id;
        ViewData["CourseName"] = course.Name;
        question = question?.Trim();
        if (string.IsNullOrEmpty(question) || question.Length > 4000)
            return AIUnavailable(id, "Enter a question between 1 and 4000 characters.", 400);

        ViewData["Question"] = question;
        Assignment? assignment = null;
        if (assignmentId.HasValue)
        {
            assignment = await database.Assignments.AsNoTracking().SingleOrDefaultAsync(a =>
                a.Id == assignmentId && a.CourseId == id && a.Course.IsActive
                && database.StudentCourses.Any(e => e.CourseId == a.CourseId && e.StudentId == UserId), ct);
            if (assignment == null) return NotFound();
            ViewData["AssignmentId"] = assignment.Id;
        }
        var readyCount = await database.CourseMaterials.CountAsync(m => m.CourseId == id && m.Status == MaterialStatus.Ready, ct);
        ViewData["ReadyMaterialCount"] = readyCount;
        if (readyCount == 0 && !tutor)
        {
            if (!await Enrolled.AnyAsync(c => c.Id == id, ct)) return NotFound();
            return View("SearchSources", new List<CourseSource>());
        }

        var conversation = tutor ? await Conversations(id, assignmentId).SingleOrDefaultAsync(ct) : null;
        if (tutor && tutorTurn.HasValue && tutorTurn != (conversation?.TurnCount ?? 0))
            return AIUnavailable(id, "This conversation has newer messages. Reopen it before asking again.", 409);
        var history = conversation == null ? [] : await RecentMessages(conversation.Id).Take(40).ToListAsync(ct);
        history.Reverse();

        var retrievalQuestion = BuildRetrievalQuestion(question, assignment);
        var previousStudentQuestion = history.LastOrDefault(m => !m.IsAssistant)?.Content;
        var materialRetrievalQuestion = tutor
            ? BuildMaterialRetrievalQuestion(question, assignment, previousStudentQuestion)
            : retrievalQuestion;
        var sources = new List<CourseSource>();
        if (readyCount > 0)
        {
            var response = await ai.PostJsonAsync<SourceRequest, SourceResponse>("rag/retrieve", new(materialRetrievalQuestion, id, 20), ct);
            if (!response.Success || response.Data?.CourseId != id || response.Data.Results is null)
                return AIUnavailable(id, "Course sources could not be searched right now. Check that the AI service is running and try again.");

            var hits = response.Data.Results
                .Where(hit => hit?.Metadata is { CourseId: var courseId, MaterialId: > 0, PageNumber: > 0 } && courseId == id
                    && !string.IsNullOrWhiteSpace(hit.Metadata.ChunkId)
                    && double.IsFinite(hit.Score) && hit.Score >= options.Value.SourceMinimumScore && hit.Score <= 1.000001
                    && !string.IsNullOrWhiteSpace(hit.Text))
                .OrderByDescending(hit => hit.Score)
                .DistinctBy(hit => (hit.Metadata!.MaterialId, hit.Metadata.ChunkId)).ToList();
            var ids = hits.Select(hit => hit.Metadata!.MaterialId).Distinct().ToArray();
            var allowed = await database.CourseMaterials.AsNoTracking()
                .Where(m => m.CourseId == id && m.Status == MaterialStatus.Ready && ids.Contains(m.Id)
                    && Enrolled.Any(c => c.Id == m.CourseId))
                .ToDictionaryAsync(m => m.Id, m => m.OriginalFileName, ct);
            sources = hits.Where(hit => allowed.ContainsKey(hit.Metadata!.MaterialId)).Take(3)
                .Select(hit => new CourseSource(allowed[hit.Metadata!.MaterialId], hit.Metadata.PageNumber, hit.Text)
                { MaterialId = hit.Metadata.MaterialId, ChunkId = hit.Metadata.ChunkId, Similarity = hit.Score }).ToList();
        }
        if (tutor && sources.Count == 0 && course.AllowSharedMaterialSearch)
        {
            var candidateIds = await database.CourseMaterials.AsNoTracking()
                .Where(m => m.IsShared && m.Status == MaterialStatus.Ready && m.Course.IsActive
                    && m.CourseId != id && m.Course.EducationLevel == course.EducationLevel
                    && m.Course.GradeLevel == course.GradeLevel)
                .OrderByDescending(m => m.Id).Select(m => m.Id).Take(100).ToListAsync(ct);
            if (candidateIds.Count > 0)
            {
                var shared = await ai.PostJsonAsync<SharedSourceRequest, SourceResponse>(
                    "rag/retrieve-shared",
                    new(materialRetrievalQuestion, id, course.EducationLevel.ToString(), course.GradeLevel, candidateIds, 20), ct);
                if (!shared.Success || shared.Data?.CourseId != id || shared.Data.Results is null)
                    return AIUnavailable(id, "Shared course sources could not be searched right now. Please try again later.");

                var allowedShared = await database.CourseMaterials.AsNoTracking()
                    .Where(m => candidateIds.Contains(m.Id) && m.IsShared && m.Status == MaterialStatus.Ready
                        && m.Course.IsActive && m.CourseId != id
                        && m.Course.EducationLevel == course.EducationLevel && m.Course.GradeLevel == course.GradeLevel)
                    .Select(m => new SharedMaterialAccess(m.Id, m.CourseId, m.Course.Name, m.OriginalFileName))
                    .ToDictionaryAsync(m => m.Id, ct);
                sources = shared.Data.Results
                    .Where(hit => hit?.Metadata is { MaterialId: > 0, PageNumber: > 0 }
                        && allowedShared.TryGetValue(hit.Metadata.MaterialId, out var access)
                        && hit.Metadata.CourseId == access.CourseId
                        && !string.IsNullOrWhiteSpace(hit.Metadata.ChunkId)
                        && double.IsFinite(hit.Score) && hit.Score >= options.Value.SourceMinimumScore && hit.Score <= 1.000001
                        && !string.IsNullOrWhiteSpace(hit.Text))
                    .OrderByDescending(hit => hit.Score)
                    .DistinctBy(hit => (hit.Metadata!.MaterialId, hit.Metadata.ChunkId)).Take(3)
                    .Select(hit =>
                    {
                        var access = allowedShared[hit.Metadata!.MaterialId];
                        return new CourseSource(access.FileName, hit.Metadata.PageNumber, hit.Text)
                        {
                            ChunkId = hit.Metadata.ChunkId,
                            Similarity = hit.Score,
                            SourceType = "shared",
                            OriginCourseName = access.CourseName
                        };
                    }).ToList();
            }
        }
        if (tutor && sources.Count == 0 && course.AllowWebSearch)
        {
            var web = await ai.PostJsonAsync<WebSearchRequest, WebSearchResponse>(
                "web/search", new(retrievalQuestion), ct);
            if (!web.Success || web.Data?.Results is null)
                return AIUnavailable(id, "Web sources could not be searched right now. Please try again later.");
            sources = web.Data.Results
                .Where(hit => hit.SourceType == "web"
                    && !string.IsNullOrWhiteSpace(hit.Title) && hit.Title.Length <= 300
                    && !string.IsNullOrWhiteSpace(hit.Text) && hit.Text.Length <= 2000
                    && IsSafeWebUrl(hit.Url)
                    && double.IsFinite(hit.Score) && hit.Score >= 0 && hit.Score <= 1)
                .OrderByDescending(hit => hit.Score).Take(3)
                .Select((hit, index) => new CourseSource(hit.Title, 0, hit.Text)
                {
                    ChunkId = $"web-{index + 1}",
                    Similarity = hit.Score,
                    SourceType = "web",
                    Url = hit.Url,
                    RetrievedAt = hit.RetrievedAt
                }).ToList();
        }
        if (!await Enrolled.AnyAsync(c => c.Id == id, ct)) return NotFound();
        ViewData["CourseId"] = id;
        if (!tutor) return View(sources);
        course = await Enrolled.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (course == null) return NotFound();
        var tutorSources = sources.Select((source, index) => new TutorSource(
            $"s{index+1}", source.Text, source.SourceType,
            source.SourceType is "web" or "shared" ? source.FileName : null, source.Url)).ToList();
        var tutorAssignment = assignment == null ? null : new TutorAssignmentContext(
            assignment.Id,
            assignment.Title,
            assignment.Description.Length > 4000 ? assignment.Description[..4000] : assignment.Description);
        var tutorHistory = history.TakeLast(6)
            .Select(message => new TutorHistoryMessage(message.IsAssistant ? "assistant" : "user",
                LimitHistoryContent(message.Content))).ToList();
        var reply = await ai.PostJsonAsync<TutorRequest, TutorResponse>("tutor/answer",
            new(question, new(id, course.EducationLevel.ToString(), course.GradeLevel), tutorSources, tutorAssignment,
                tutorHistory), ct);
        if (!await Enrolled.AnyAsync(c => c.Id == id, ct)) return NotFound();
        if (!reply.Success || reply.Data == null || string.IsNullOrWhiteSpace(reply.Data.Explanation)
            || reply.Data.Explanation.Length > 6000 || string.IsNullOrWhiteSpace(reply.Data.NextStep)
            || reply.Data.NextStep.Length > 1000
            || reply.Data.Status is not ("answered" or "no_source" or "guidance_only")
            || reply.Data.Citations == null
            || reply.Data.Citations.Any(key => !tutorSources.Any(source => source.SourceId == key)))
            return AIUnavailable(id, "The AI Tutor could not prepare a reply. Please try again later.");

        if (conversation == null)
        {
            conversation = new AIConversation { CourseId = id, AssignmentId = assignmentId, StudentId = UserId };
            database.AIConversations.Add(conversation);
        }
        var turn = ++conversation.TurnCount;
        conversation.Messages.Add(new AIMessage { Turn = turn, Content = question });
        conversation.Messages.Add(new AIMessage
        {
            Turn = turn,
            IsAssistant = true,
            Content = reply.Data.Explanation,
            NextStep = reply.Data.NextStep
        });
        try
        {
            await database.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException ||
            exception.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
        {
            return AIUnavailable(id, "This conversation has newer messages. Reopen it before asking again.", 409);
        }
        ViewData["Sources"] = sources;
        ViewData["TutorTurn"] = turn;
        return View("Tutor", new TutorPage(history, reply.Data));
    }

    private static string LimitHistoryContent(string content)
    {
        const int limit = 1500;
        return content.Length <= limit ? content : content[..(char.IsHighSurrogate(content[limit - 1]) ? limit - 1 : limit)];
    }
}

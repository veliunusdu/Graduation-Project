namespace HomeworkPlatform.Web.Models;

public sealed record TutorCitationViewModel(
    string SourceType,
    string Title,
    int? PageNumber,
    int? DownloadMaterialId,
    string? OriginCourseName,
    string? Url,
    DateTimeOffset? RetrievedAt);

public sealed record TutorTurnViewModel(
    int Sequence,
    string Question,
    string Explanation,
    string NextStep,
    string Status,
    DateTime CreatedAtUtc,
    IReadOnlyList<TutorCitationViewModel> Citations);

public sealed record TutorConversationViewModel(
    int CourseId,
    string CourseName,
    int? AssignmentId,
    string? AssignmentTitle,
    IReadOnlyList<TutorTurnViewModel> Turns,
    string? NoticeMessage = null,
    string? DraftQuestion = null);

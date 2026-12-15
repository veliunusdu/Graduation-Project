using System.Net;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace HomeworkPlatform.Web.Services.AI;

internal sealed class SubmissionAnalysisWorker(IServiceScopeFactory scopeFactory,
    ILogger<SubmissionAnalysisWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(5);
    private record Outcome(AnalysisStatus Status, string? Error, SubmissionAnalysisContract.ValidatedResult? Result = null);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (await RunNextAsync(scope.ServiceProvider, stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning("The analysis worker could not process the queue ({ExceptionType}).",
                    exception.GetType().Name);
            }
            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task<bool> RunNextAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var now = DateTime.UtcNow;
        var expiredBefore = now - ClaimLifetime;
        var next = await db.AIAnalyses.AsNoTracking()
            .Where(a => a.Status == AnalysisStatus.Pending
                || (a.Status == AnalysisStatus.Running && a.StartedAt < expiredBefore))
            .OrderBy(a => a.Id).Select(a => new { a.Id, a.Status, a.StartedAt }).FirstOrDefaultAsync(ct);
        if (next == null) return false;
        if (next.Status == AnalysisStatus.Running)
        {
            await FinishAsync(db, next.Id, next.StartedAt!.Value, new(AnalysisStatus.Failed, "interrupted"), ct);
            return true;
        }

        var claimed = await db.AIAnalyses.Where(a => a.Id == next.Id && a.Status == AnalysisStatus.Pending)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.Status, AnalysisStatus.Running)
                .SetProperty(a => a.StartedAt, now), ct);
        if (claimed != 1) return true;

        var analysis = await db.AIAnalyses.AsNoTracking()
            .Include(a => a.Submission).ThenInclude(s => s.Assignment).ThenInclude(a => a.Course)
            .Include(a => a.Submission).ThenInclude(s => s.Assignment).ThenInclude(a => a.Requirements)
            .Include(a => a.Submission).ThenInclude(s => s.Assignment).ThenInclude(a => a.RubricCriteria)
            .AsSplitQuery().SingleOrDefaultAsync(a => a.Id == next.Id, ct);
        if (analysis == null) return true;

        Outcome outcome;
        try
        {
            outcome = await AnalyzeAsync(analysis, services, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FinishAsync(db, next.Id, now, new(AnalysisStatus.Failed, "interrupted"), CancellationToken.None);
            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Submission analysis {AnalysisId} failed ({ExceptionType}).",
                next.Id, exception.GetType().Name);
            outcome = new(AnalysisStatus.Failed, "processing_failed");
        }

        await FinishAsync(db, next.Id, now, outcome, ct, analysis);
        return true;
    }

    private static async Task<Outcome> AnalyzeAsync(
        AIAnalysis analysis, IServiceProvider services, CancellationToken ct)
    {
        if (analysis.Submission.UpdatedAt != analysis.SubmissionVersion)
            return new(AnalysisStatus.Failed, "submission_changed");
        if (string.IsNullOrWhiteSpace(analysis.Submission.Assignment.Description)
            && analysis.Submission.Assignment.Requirements.Count == 0)
            return new(AnalysisStatus.Failed, "missing_instructions");

        SubmissionAnalysisArchive.Result archive;
        try
        {
            archive = await services.GetRequiredService<SubmissionAnalysisArchive>().ReadAsync(analysis.Submission, ct);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return new(AnalysisStatus.Failed, "invalid_archive");
        }
        if (archive.SourceFiles.Count == 0)
            return new(AnalysisStatus.Failed, "no_sources");

        var request = SubmissionAnalysisContract.Create(analysis, archive);
        var ai = services.GetRequiredService<AIServiceClient>();
        var reply = await ai.PostJsonAsync<SubmissionAnalysisContract.Request, SubmissionAnalysisContract.Response>(
            SubmissionAnalysisContract.Endpoint, request, ct);
        if (!reply.Success)
            return new(AnalysisStatus.Failed, reply.Error switch
            {
                { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.NotImplemented } => "endpoint_unavailable",
                { Code: "invalid_response" } => "invalid_response",
                _ => "service_error"
            });
        var result = SubmissionAnalysisContract.ValidateResult(request, reply.Data);
        return result?.Status switch
        {
            AnalysisStatus.Completed => new(AnalysisStatus.Completed, null, result),
            AnalysisStatus.Partial => new(AnalysisStatus.Partial, "partial_result", result),
            AnalysisStatus.Failed => new(AnalysisStatus.Failed, "analysis_failed", result),
            _ => new(AnalysisStatus.Failed, "invalid_response")
        };
    }

    private static async Task FinishAsync(ApplicationDbContext db, int id, DateTime claimedAt,
        Outcome outcome, CancellationToken ct, AIAnalysis? analysis = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (analysis != null && !await db.Submissions.AnyAsync(s =>
            s.Id == analysis.SubmissionId && s.UpdatedAt == analysis.SubmissionVersion, ct))
            outcome = new(AnalysisStatus.Failed, "submission_changed");

        var finished = DateTime.UtcNow;
        var summary = outcome.Result?.OverallSummary;
        var modelVersion = outcome.Result?.ModelVersion;
        var feedbackDraft = outcome.Result?.FeedbackDraft;
        var suggestedGrade = outcome.Result?.SuggestedGrade;
        var updated = await db.AIAnalyses.Where(a => a.Id == id && a.Status == AnalysisStatus.Running && a.StartedAt == claimedAt)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.Status, outcome.Status)
                .SetProperty(a => a.ErrorCode, outcome.Error).SetProperty(a => a.CompletedAt, finished)
                .SetProperty(a => a.OverallSummary, summary).SetProperty(a => a.ModelVersion, modelVersion)
                .SetProperty(a => a.FeedbackDraft, feedbackDraft).SetProperty(a => a.SuggestedGrade, suggestedGrade), ct);
        if (updated == 1 && outcome.Result?.Findings is { Count: > 0 } findings)
        {
            foreach (var finding in findings) finding.AIAnalysisId = id;
            db.AIAnalysisFindings.AddRange(findings);
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }
}

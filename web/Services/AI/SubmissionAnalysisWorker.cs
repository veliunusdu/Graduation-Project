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
            await FinishAsync(db, next.Id, next.StartedAt!.Value, AnalysisStatus.Failed, "interrupted", ct);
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

        (AnalysisStatus Status, string? Error) result;
        try
        {
            result = await AnalyzeAsync(analysis, services, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FinishAsync(db, next.Id, now, AnalysisStatus.Failed, "interrupted", CancellationToken.None);
            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Submission analysis {AnalysisId} failed ({ExceptionType}).",
                next.Id, exception.GetType().Name);
            result = (AnalysisStatus.Failed, "processing_failed");
        }

        if (!await db.Submissions.AnyAsync(s => s.Id == analysis.SubmissionId && s.UpdatedAt == analysis.SubmissionVersion, ct))
            result = (AnalysisStatus.Failed, "submission_changed");
        await FinishAsync(db, next.Id, now, result.Status, result.Error, ct);
        return true;
    }

    private static async Task<(AnalysisStatus, string?)> AnalyzeAsync(
        AIAnalysis analysis, IServiceProvider services, CancellationToken ct)
    {
        if (analysis.Submission.UpdatedAt != analysis.SubmissionVersion)
            return (AnalysisStatus.Failed, "submission_changed");
        if (string.IsNullOrWhiteSpace(analysis.Submission.Assignment.Description)
            && analysis.Submission.Assignment.Requirements.Count == 0)
            return (AnalysisStatus.Failed, "missing_instructions");

        SubmissionAnalysisArchive.Result archive;
        try
        {
            archive = await services.GetRequiredService<SubmissionAnalysisArchive>().ReadAsync(analysis.Submission, ct);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return (AnalysisStatus.Failed, "invalid_archive");
        }
        if (archive.SourceFiles.Count == 0)
            return (AnalysisStatus.Failed, "no_sources");

        var request = SubmissionAnalysisContract.Create(analysis, archive);
        var ai = services.GetRequiredService<AIServiceClient>();
        var reply = await ai.PostJsonAsync<SubmissionAnalysisContract.Request, SubmissionAnalysisContract.Response>(
            SubmissionAnalysisContract.Endpoint, request, ct);
        if (!reply.Success)
            return (AnalysisStatus.Failed, reply.Error?.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented
                ? "endpoint_unavailable" : "service_error");
        var status = SubmissionAnalysisContract.GetStatus(request, reply.Data);
        return status switch
        {
            AnalysisStatus.Completed => (AnalysisStatus.Completed, null),
            AnalysisStatus.Partial => (AnalysisStatus.Partial, "partial_result"),
            AnalysisStatus.Failed => (AnalysisStatus.Failed, "analysis_failed"),
            _ => (AnalysisStatus.Failed, "invalid_response")
        };
    }

    private static Task FinishAsync(ApplicationDbContext db, int id, DateTime claimedAt, AnalysisStatus status,
        string? error, CancellationToken ct)
    {
        var finished = DateTime.UtcNow;
        return db.AIAnalyses.Where(a => a.Id == id && a.Status == AnalysisStatus.Running && a.StartedAt == claimedAt)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.Status, status).SetProperty(a => a.ErrorCode, error)
                .SetProperty(a => a.CompletedAt, finished), ct);
    }
}

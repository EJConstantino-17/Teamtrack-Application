using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;

namespace TeamTrack.Services;

public sealed class PeerEvaluationService(ApplicationDbContext db, ProjectWorkspaceService workspaces)
{
    // With three raters, a teammate who knows their own rating cannot isolate the only other score.
    public const int MinimumRatingsToPublish = 3;

    public async Task<EvaluationResult> SetOpenAsync(int projectId, string userId, bool open, CancellationToken ct)
    {
        await using var transaction = await workspaces.LockProjectAsync(projectId, ct);
        var actor = await FindMemberAsync(projectId, userId, ct);
        if (actor?.IsLeader != true)
        {
            return EvaluationResult.NotFound;
        }

        if (ProjectWorkspaceService.IsReadOnly(actor.Project))
        {
            return EvaluationResult.Unavailable;
        }

        var evaluation = await db.PeerEvaluations.FindAsync([projectId], ct);
        var now = DateTimeOffset.UtcNow;
        if (open)
        {
            if (evaluation is not null)
            {
                return EvaluationResult.Unavailable;
            }

            if (await ActiveMembers(projectId).CountAsync(ct) < 2)
            {
                return EvaluationResult.NotEnoughMembers;
            }

            db.PeerEvaluations.Add(new PeerEvaluation
            {
                ProjectId = projectId, OpenedByMemberId = actor.Id, OpenedAt = now
            });
            workspaces.Log(actor, "PeerEvaluationOpened", "Opened peer evaluation.", now);
        }
        else
        {
            if (evaluation is null || evaluation.ClosedAt is not null)
            {
                return EvaluationResult.Unavailable;
            }

            evaluation.ClosedAt = now;
            workspaces.Log(actor, "PeerEvaluationClosed", "Closed peer evaluation.", now);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return EvaluationResult.Success;
    }

    public async Task<EvaluationResult> SubmitAsync(
        int projectId, string userId, IReadOnlyList<PeerRatingInput> ratings, CancellationToken ct)
    {
        await using var transaction = await workspaces.LockProjectAsync(projectId, ct);
        var actor = await FindMemberAsync(projectId, userId, ct);
        if (actor is null)
        {
            return EvaluationResult.NotFound;
        }

        if (await db.PeerEvaluationSubmissions.AnyAsync(item =>
            item.ProjectId == projectId && item.RaterMemberId == actor.Id, ct))
        {
            return EvaluationResult.AlreadySubmitted;
        }

        var evaluation = await db.PeerEvaluations.FindAsync([projectId], ct);
        if (evaluation is null || evaluation.ClosedAt.HasValue || ProjectWorkspaceService.IsReadOnly(actor.Project))
        {
            return EvaluationResult.Unavailable;
        }

        var teammateIds = await ActiveMembers(projectId).Where(item => item.Id != actor.Id)
            .Select(item => item.Id).ToListAsync(ct);
        if (teammateIds.Count == 0 || ratings.Count != teammateIds.Count
            || !teammateIds.ToHashSet().SetEquals(ratings.Select(item => item.MemberId)))
        {
            return EvaluationResult.InvalidTeam;
        }

        var now = DateTimeOffset.UtcNow;
        var submission = new PeerEvaluationSubmission
        {
            ProjectId = projectId, RaterMemberId = actor.Id, SubmittedAt = now
        };
        db.PeerEvaluationSubmissions.Add(submission);
        db.PeerRatings.AddRange(ratings.Select(item => new PeerRating
        {
            ProjectId = projectId, RaterMemberId = actor.Id, RatedMemberId = item.MemberId,
            QualityOfWork = (byte)item.QualityOfWork, Reliability = (byte)item.Reliability,
            Teamwork = (byte)item.Teamwork, Participation = (byte)item.Participation,
            Comment = item.Comment?.Trim()
        }));

        var submittedCount = await db.PeerEvaluationSubmissions.CountAsync(item => item.ProjectId == projectId, ct);
        if (submittedCount == teammateIds.Count)
        {
            evaluation.ClosedAt = now;
        }

        // Submissions deliberately do not create activity rows that would identify the rater.
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return EvaluationResult.Success;
    }

    internal static Task<bool> IsOpenAsync(ApplicationDbContext db, int projectId, CancellationToken ct) =>
        db.PeerEvaluations.AnyAsync(item => item.ProjectId == projectId && item.ClosedAt == null, ct);

    private IQueryable<ProjectMember> ActiveMembers(int id) =>
        db.ProjectMembers.Where(item => item.ProjectId == id && item.RemovedAt == null);

    private Task<ProjectMember?> FindMemberAsync(int id, string userId, CancellationToken ct) =>
        ActiveMembers(id).Include(item => item.Project).SingleOrDefaultAsync(item => item.UserId == userId, ct);
}

public enum EvaluationResult
{
    Success,
    NotFound,
    Unavailable,
    NotEnoughMembers,
    AlreadySubmitted,
    InvalidTeam
}

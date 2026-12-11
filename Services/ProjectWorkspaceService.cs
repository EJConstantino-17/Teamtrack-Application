using System.Data;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TeamTrack.Data;
using TeamTrack.Models;

namespace TeamTrack.Services;

public sealed class ProjectWorkspaceService(ApplicationDbContext db)
{
    public const int MemberLimit = 12;

    public async Task<int?> CreateAsync(CreateProjectInput input, string userId, CancellationToken ct)
    {
        ProjectGroup group;
        if (input.GroupId is int groupId)
        {
            var ownedGroup = await db.ProjectGroups.SingleOrDefaultAsync(
                group => group.Id == groupId && group.CreatedById == userId, ct);
            if (ownedGroup is null)
            {
                return null;
            }

            group = ownedGroup;
        }
        else
        {
            group = new ProjectGroup { Name = input.GroupName!.Trim(), CreatedById = userId };
            db.ProjectGroups.Add(group);
        }

        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Group = group,
            Title = input.Title.Trim(),
            Description = input.Description.Trim(),
            StartDate = input.StartDate!.Value,
            TargetEndDate = input.TargetEndDate!.Value
        };
        var leader = new ProjectMember { Project = project, UserId = userId, IsLeader = true, JoinedAt = now };
        db.ProjectMembers.Add(leader);
        if (input.GroupId is null)
        {
            Log(leader, "GroupCreated", "Created the group.", now);
        }

        Log(leader, "ProjectCreated", "Created the project and joined as leader.", now);
        await db.SaveChangesAsync(ct);
        return project.Id;
    }

    public async Task<(WorkspaceResult Result, string? Code)> InviteAsync(
        int id, string userId, string? email, string? recipientUserId, CancellationToken ct)
    {
        await using var transaction = await LockProjectAsync(id, ct);
        var leader = await FindLeaderAsync(id, userId, ct);
        if (leader is null)
        {
            return (WorkspaceResult.NotFound, null);
        }

        if (IsReadOnly(leader.Project))
        {
            return (WorkspaceResult.ReadOnly, null);
        }

        var members = ActiveMembers(id);
        if (recipientUserId is not null && await members.AnyAsync(member => member.UserId == recipientUserId, ct))
        {
            return (WorkspaceResult.AlreadyMember, null);
        }

        if (await members.CountAsync(ct) >= MemberLimit)
        {
            return (WorkspaceResult.Full, null);
        }

        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var now = DateTimeOffset.UtcNow;
        db.ProjectInvitations.Add(new ProjectInvitation
        {
            ProjectId = id,
            InvitedByMemberId = leader.Id,
            RecipientEmail = email,
            TokenHash = HashCode(code)!,
            CreatedAt = now,
            ExpiresAt = now.AddDays(7)
        });
        Log(leader, "InvitationCreated", "Created a project invitation.", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (WorkspaceResult.Success, code);
    }

    public async Task<ProjectInvitationPreview?> PreviewAsync(string? code, string? email, CancellationToken ct)
    {
        var hash = HashCode(code);
        if (hash is null)
        {
            return null;
        }

        var invitation = await db.ProjectInvitations.AsNoTracking()
            .Include(item => item.Project).ThenInclude(project => project.Group)
            .SingleOrDefaultAsync(item => item.TokenHash == hash, ct);
        return invitation is null || !MatchesRecipient(invitation, email)
            ? null
            : new ProjectInvitationPreview(invitation.Project.Title, invitation.Project.Group.Name,
                IsAvailable(invitation, DateTimeOffset.UtcNow));
    }

    public async Task<(WorkspaceResult Result, int ProjectId)> AcceptAsync(
        string? code, string userId, string? email, CancellationToken ct)
    {
        var hash = HashCode(code);
        if (hash is null)
        {
            return (WorkspaceResult.NotFound, 0);
        }

        var id = await db.ProjectInvitations.Where(item => item.TokenHash == hash)
            .Select(item => (int?)item.ProjectId).SingleOrDefaultAsync(ct);
        if (id is null)
        {
            return (WorkspaceResult.NotFound, 0);
        }

        await using var transaction = await LockProjectAsync(id.Value, ct);
        var invitation = await db.ProjectInvitations.Include(item => item.Project)
            .SingleAsync(item => item.TokenHash == hash, ct);
        if (!MatchesRecipient(invitation, email))
        {
            return (WorkspaceResult.NotFound, 0);
        }

        var member = await db.ProjectMembers.SingleOrDefaultAsync(
            item => item.ProjectId == id && item.UserId == userId, ct);
        var now = DateTimeOffset.UtcNow;
        if (!IsAvailable(invitation, now))
        {
            return invitation.AcceptedByMemberId is int acceptedBy && member?.Id == acceptedBy && member.RemovedAt is null
                ? (WorkspaceResult.Success, id.Value)
                : (WorkspaceResult.Unavailable, id.Value);
        }

        if (member is { RemovedAt: null })
        {
            return (WorkspaceResult.Success, id.Value);
        }

        if (await PeerEvaluationService.IsOpenAsync(db, id.Value, ct))
        {
            return (WorkspaceResult.EvaluationOpen, id.Value);
        }

        if (await ActiveMembers(id.Value).CountAsync(ct) >= MemberLimit)
        {
            return (WorkspaceResult.Full, id.Value);
        }

        if (member is null)
        {
            member = new ProjectMember { ProjectId = id.Value, UserId = userId, JoinedAt = now };
            db.ProjectMembers.Add(member);
        }
        else
        {
            member.JoinedAt = now;
            member.RemovedAt = null;
        }

        invitation.AcceptedAt = now;
        invitation.AcceptedBy = member;
        Log(member, "MemberAdded", "Accepted an invitation and joined the project.", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (WorkspaceResult.Success, id.Value);
    }

    public async Task<WorkspaceResult> RemoveAsync(int id, int memberId, string userId, CancellationToken ct)
    {
        await using var transaction = await LockProjectAsync(id, ct);
        var leader = await FindLeaderAsync(id, userId, ct);
        if (leader is null)
        {
            return WorkspaceResult.NotFound;
        }

        if (IsReadOnly(leader.Project))
        {
            return WorkspaceResult.ReadOnly;
        }

        if (await PeerEvaluationService.IsOpenAsync(db, id, ct))
        {
            return WorkspaceResult.EvaluationOpen;
        }

        var member = await ActiveMembers(id).Include(item => item.User)
            .SingleOrDefaultAsync(item => item.Id == memberId && !item.IsLeader, ct);
        if (member is null)
        {
            return WorkspaceResult.NotFound;
        }

        var now = DateTimeOffset.UtcNow;
        var isSoleAssignee = await db.TaskAssignments.AnyAsync(assignment =>
            assignment.ProjectId == id && assignment.ProjectMemberId == member.Id
            && assignment.UnassignedAt == null && assignment.Task.Status != ProjectTaskStatus.Done
            && !db.TaskAssignments.Any(other => other.ProjectId == id
                && other.ProjectTaskId == assignment.ProjectTaskId && other.ProjectMemberId != member.Id
                && other.UnassignedAt == null && other.Member.RemovedAt == null), ct);
        if (isSoleAssignee)
        {
            return WorkspaceResult.ReassignmentRequired;
        }

        var openAssignments = await db.TaskAssignments.Where(assignment =>
            assignment.ProjectId == id && assignment.ProjectMemberId == member.Id
            && assignment.UnassignedAt == null && assignment.Task.Status != ProjectTaskStatus.Done).ToListAsync(ct);
        foreach (var assignment in openAssignments)
        {
            assignment.UnassignedAt = now;
        }

        member.RemovedAt = now;
        Log(leader, "MemberRemoved", $"Removed {member.User.FullName} from the project.", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return WorkspaceResult.Success;
    }

    public async Task<WorkspaceResult> TransferLeadershipAsync(
        int id, int memberId, string userId, CancellationToken ct)
    {
        await using var transaction = await LockProjectAsync(id, ct);
        var leader = await FindLeaderAsync(id, userId, ct);
        if (leader is null)
        {
            return WorkspaceResult.NotFound;
        }

        if (IsReadOnly(leader.Project))
        {
            return WorkspaceResult.ReadOnly;
        }

        var successor = await ActiveMembers(id).Include(item => item.User)
            .SingleOrDefaultAsync(item => item.Id == memberId && !item.IsLeader, ct);
        if (successor is null)
        {
            return WorkspaceResult.NotFound;
        }

        leader.IsLeader = false;
        successor.IsLeader = true;
        Log(leader, "LeadershipTransferred", $"Transferred project leadership to {successor.User.FullName}.",
            DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return WorkspaceResult.Success;
    }

    public async Task<WorkspaceResult> CloseAsync(int id, bool archive, string userId, CancellationToken ct)
    {
        await using var transaction = await LockProjectAsync(id, ct);
        var leader = await FindLeaderAsync(id, userId, ct);
        if (leader is null)
        {
            return WorkspaceResult.NotFound;
        }

        var project = leader.Project;
        if (project.ArchivedAt.HasValue || (!archive && project.CompletedAt.HasValue))
        {
            return WorkspaceResult.Success;
        }

        var now = DateTimeOffset.UtcNow;
        var evaluation = await db.PeerEvaluations.FindAsync([id], ct);
        if (evaluation is { ClosedAt: null })
        {
            evaluation.ClosedAt = now;
            Log(leader, "PeerEvaluationClosed", "Closed peer evaluation when closing the project.", now);
        }

        if (archive)
        {
            project.ArchivedAt = now;
            Log(leader, "ProjectArchived", "Archived the project.", now);
        }
        else
        {
            project.CompletedAt = now;
            Log(leader, "ProjectCompleted", "Marked the project as completed.", now);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return WorkspaceResult.Success;
    }

    private IQueryable<ProjectMember> ActiveMembers(int id) =>
        db.ProjectMembers.Where(item => item.ProjectId == id && item.RemovedAt == null);

    private Task<ProjectMember?> FindLeaderAsync(int id, string userId, CancellationToken ct) =>
        ActiveMembers(id).Include(item => item.Project)
            .SingleOrDefaultAsync(item => item.UserId == userId && item.IsLeader, ct);

    // Serialize membership and lifecycle writes for a workspace, including the seat count.
    internal async Task<IDbContextTransaction> LockProjectAsync(int id, CancellationToken ct)
    {
        var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock
                    @Resource = {$"TeamTrack:Project:{id}"}, @LockMode = 'Exclusive', @LockTimeout = 10000;
                IF @result < 0 THROW 51001, 'Could not lock the project workspace.', 1;
                """, ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    internal void Log(ProjectMember actor, string type, string description, DateTimeOffset now) =>
        db.ProjectActivities.Add(new ProjectActivity
        {
            Project = actor.Project,
            ProjectId = actor.ProjectId,
            Actor = actor,
            EventType = type,
            Description = description,
            OccurredAt = now
        });

    internal static bool IsReadOnly(Project project) =>
        project.CompletedAt.HasValue || project.ArchivedAt.HasValue;

    private static bool IsAvailable(ProjectInvitation invitation, DateTimeOffset now) =>
        invitation.AcceptedAt is null && invitation.RevokedAt is null
        && invitation.ExpiresAt > now && !IsReadOnly(invitation.Project);

    private static bool MatchesRecipient(ProjectInvitation invitation, string? email) =>
        invitation.RecipientEmail is null || string.Equals(invitation.RecipientEmail, email, StringComparison.OrdinalIgnoreCase);

    private static string? HashCode(string? code) => code is { Length: 43 }
        ? Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)))
        : null;
}

public enum WorkspaceResult
{
    Success,
    NotFound,
    ReadOnly,
    AlreadyMember,
    Full,
    ReassignmentRequired,
    EvaluationOpen,
    Unavailable
}

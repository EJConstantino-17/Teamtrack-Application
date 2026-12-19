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
        var result = await new GroupWorkspaceService(db).CreateProjectAsync(input, userId, ct);
        return result.Status == GroupStatus.Success ? result.ProjectId : null;
    }

    public async Task<(WorkspaceResult Result, string? Code)> InviteAsync(
        int id, string userId, string? email, string? recipientUserId, CancellationToken ct,
        bool includeGroupMembership = false)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(recipientUserId))
        {
            return (WorkspaceResult.RecipientNotRegistered, null);
        }

        await using var transaction = await LockProjectAsync(id, ct);
        var leader = await FindLeaderAsync(id, userId, ct);
        if (leader is null)
        {
            return (WorkspaceResult.NotFound, null);
        }

        if (!string.IsNullOrWhiteSpace(recipientUserId))
        {
            // Keep the recipient alive until this invitation transaction completes.
            // RecipientEmail has no FK: without this lock, an in-flight invitation
            // could be inserted after account deletion and escape its revocation pass.
            var recipientExists = await db.Users.FromSqlInterpolated($"""
                SELECT * FROM [AspNetUsers] WITH (HOLDLOCK) WHERE [Id] = {recipientUserId}
                """).AsNoTracking().AnyAsync(ct);
            if (!recipientExists)
            {
                return (WorkspaceResult.Unavailable, null);
            }
        }

        if (IsReadOnly(leader.Project))
        {
            return (WorkspaceResult.ReadOnly, null);
        }

        // Recheck the registered account here as well as in the controller.
        // No caller can create a generic or unregistered-recipient invitation.
        var account = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == recipientUserId, ct);
        if (!ProjectInvitationRules.MatchesRegisteredRecipient(account, email, recipientUserId))
        {
            return (WorkspaceResult.RecipientNotRegistered, null);
        }

        var members = ActiveMembers(id);
        var alreadyProjectMember = await members.AnyAsync(member => member.UserId == recipientUserId, ct);
        GroupInvitationAvailability? groupAvailability = null;
        if (includeGroupMembership)
        {
            var group = await db.ProjectGroups.SingleAsync(item => item.Id == leader.Project.ProjectGroupId, ct);
            groupAvailability = await GetGroupInvitationAvailabilityAsync(group, userId, recipientUserId, ct);
            if (groupAvailability.Result != WorkspaceResult.Success)
            {
                return (groupAvailability.Result, null);
            }
        }

        if (alreadyProjectMember && (!includeGroupMembership || groupAvailability!.AlreadyMember))
        {
            return (WorkspaceResult.AlreadyMember, null);
        }

        if (!alreadyProjectMember && await members.CountAsync(ct) >= MemberLimit)
        {
            return (WorkspaceResult.Full, null);
        }

        var now = DateTimeOffset.UtcNow;
        var expiresAt = ProjectInvitationRules.GetNewInvitationExpiry(leader.Project.TargetEndDate, now);
        if (expiresAt is null)
        {
            return (WorkspaceResult.ProjectDeadlinePassed, null);
        }

        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        db.ProjectInvitations.Add(new ProjectInvitation
        {
            ProjectId = id,
            InvitedByMemberId = leader.Id,
            RecipientEmail = account!.Email,
            IncludeGroupMembership = includeGroupMembership,
            TokenHash = HashCode(code)!,
            CreatedAt = now,
            ExpiresAt = expiresAt.Value
        });
        Log(leader, "InvitationCreated", includeGroupMembership
            ? "Created an invitation to the project and its group for future projects."
            : "Created a project invitation.", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (WorkspaceResult.Success, code);
    }

    // Legacy combined invitations must never grant group access through a project URL.
    public Task<bool> IsProjectOnlyInvitationAsync(string? code, CancellationToken ct)
    {
        var hash = HashCode(code);
        return hash is null ? Task.FromResult(false) : db.ProjectInvitations
            .AnyAsync(item => item.TokenHash == hash && !item.IncludeGroupMembership, ct);
    }

    public async Task<ProjectInvitationPreview?> PreviewAsync(
        string? code, string userId, string? email, CancellationToken ct)
    {
        var hash = HashCode(code);
        if (hash is null || string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var invitation = await db.ProjectInvitations.AsNoTracking()
            .Include(item => item.Project).ThenInclude(project => project.Group)
            .Include(item => item.InvitedBy).ThenInclude(member => member.User)
            .SingleOrDefaultAsync(item => item.TokenHash == hash, ct);
        if (invitation is null || !ProjectInvitationRules.MatchesRecipient(invitation, email))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var alreadyMember = false;
        var evaluationOpen = false;
        var memberCount = 0;
        GroupInvitationAvailability? groupAvailability = null;
        if (ProjectInvitationRules.IsPending(invitation, now))
        {
            alreadyMember = await ActiveMembers(invitation.ProjectId).AnyAsync(member => member.UserId == userId, ct);
            evaluationOpen = await PeerEvaluationService.IsOpenAsync(db, invitation.ProjectId, ct);
            memberCount = await ActiveMembers(invitation.ProjectId).CountAsync(ct);
            if (invitation.IncludeGroupMembership)
            {
                groupAvailability = await GetGroupInvitationAvailabilityAsync(
                    invitation.Project.Group, invitation.InvitedBy.UserId, userId, ct, invitation.CreatedAt);
            }
        }

        now = DateTimeOffset.UtcNow;
        var state = ProjectInvitationRules.GetReviewState(
            invitation, now,
            alreadyMember && (!invitation.IncludeGroupMembership || groupAvailability?.AlreadyMember == true),
            evaluationOpen,
            alreadyMember && invitation.IncludeGroupMembership ? 0 : memberCount,
            MemberLimit);
        if (invitation.IncludeGroupMembership && ProjectInvitationRules.IsPending(invitation, now))
        {
            if (alreadyMember && groupAvailability?.AlreadyMember == true)
            {
                state = new(false, false, "You are already a member of this project and its group.");
            }
            else if (state.CanAccept && groupAvailability is { Result: not WorkspaceResult.Success })
            {
                state = new(false, true, groupAvailability.Reason);
            }
        }
        var expiresAt = ProjectInvitationRules.GetEffectiveExpiry(invitation);
        return new ProjectInvitationPreview(
            invitation.Project.Title, invitation.Project.Group.Name, invitation.Project.Description,
            invitation.Project.StartDate, invitation.Project.TargetEndDate, invitation.InvitedBy.User.FullName,
            expiresAt, state.CanAccept, state.CanReject, state.UnavailableReason,
            ExpiresAtProjectDeadline: expiresAt == ProjectInvitationRules.GetProjectDeadline(invitation.Project.TargetEndDate),
            IncludeGroupMembership: invitation.IncludeGroupMembership);
    }

    public async Task<(WorkspaceResult Result, int ProjectId)> AcceptAsync(
        string? code, string userId, string? email, CancellationToken ct)
    {
        var hash = HashCode(code);
        if (hash is null || string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(email))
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
        var invitation = await db.ProjectInvitations
            .Include(item => item.Project).ThenInclude(project => project.Group)
            .Include(item => item.InvitedBy)
            .SingleOrDefaultAsync(item => item.TokenHash == hash, ct);
        if (invitation is null || !ProjectInvitationRules.MatchesRecipient(invitation, email))
        {
            return (WorkspaceResult.NotFound, 0);
        }

        var member = await db.ProjectMembers.SingleOrDefaultAsync(
            item => item.ProjectId == id && item.UserId == userId, ct);
        var now = DateTimeOffset.UtcNow;
        if (!IsAvailable(invitation, now))
        {
            var acceptedByCurrentMember = invitation.AcceptedByMemberId is int acceptedBy
                && member?.Id == acceptedBy && member.RemovedAt is null;
            if (acceptedByCurrentMember && (!invitation.IncludeGroupMembership
                || await ActiveGroupMembers(invitation.Project.ProjectGroupId).AnyAsync(item => item.UserId == userId, ct)))
            {
                return (WorkspaceResult.Success, id.Value);
            }
            return (WorkspaceResult.Unavailable, id.Value);
        }

        var alreadyProjectMember = member is { RemovedAt: null };
        if (alreadyProjectMember && !invitation.IncludeGroupMembership)
        {
            return (WorkspaceResult.Success, id.Value);
        }

        if (await PeerEvaluationService.IsOpenAsync(db, id.Value, ct))
        {
            return (WorkspaceResult.EvaluationOpen, id.Value);
        }

        if (!alreadyProjectMember && await ActiveMembers(id.Value).CountAsync(ct) >= MemberLimit)
        {
            return (WorkspaceResult.Full, id.Value);
        }

        GroupMember? groupMember = null;
        if (invitation.IncludeGroupMembership)
        {
            var groupAvailability = await GetGroupInvitationAvailabilityAsync(
                invitation.Project.Group, invitation.InvitedBy.UserId, userId, ct, invitation.CreatedAt);
            if (groupAvailability.Result != WorkspaceResult.Success)
            {
                return (groupAvailability.Result, id.Value);
            }

            groupMember = await db.GroupMembers.SingleOrDefaultAsync(item =>
                item.GroupId == invitation.Project.ProjectGroupId && item.UserId == userId, ct);
        }

        // Account deletion uses the same group/project order before locking users.
        // Hold this account through both membership writes and recheck its current email.
        var account = await db.Users.FromSqlInterpolated($"""
            SELECT * FROM [AspNetUsers] WITH (HOLDLOCK) WHERE [Id] = {userId}
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        if (!ProjectInvitationRules.MatchesRegisteredRecipient(account, email, userId)
            || !ProjectInvitationRules.MatchesRecipient(invitation, account?.Email))
        {
            return (WorkspaceResult.NotFound, 0);
        }

        // Database reads may finish after the deadline. Recheck immediately
        // before changing membership, including for codes issued by older versions.
        now = DateTimeOffset.UtcNow;
        if (!IsAvailable(invitation, now))
        {
            return (WorkspaceResult.Unavailable, id.Value);
        }

        if (!alreadyProjectMember)
        {
            if (member is null)
            {
                member = new ProjectMember
                {
                    Project = invitation.Project, ProjectId = id.Value, UserId = userId, JoinedAt = now
                };
                db.ProjectMembers.Add(member);
            }
            else
            {
                member.JoinedAt = now;
                member.RemovedAt = null;
                member.IsLeader = false;
            }
            Log(member, "MemberAdded", "Accepted an invitation and joined the project.", now);
        }

        if (invitation.IncludeGroupMembership && groupMember is not { RemovedAt: null })
        {
            if (groupMember is null)
            {
                db.GroupMembers.Add(new GroupMember
                {
                    GroupId = invitation.Project.ProjectGroupId, UserId = userId, JoinedAt = now
                });
            }
            else
            {
                groupMember.JoinedAt = now;
                groupMember.RemovedAt = null;
                groupMember.IsManager = false;
            }
            Log(member!, "GroupMembershipAccepted", "Accepted an invitation to join the group for future projects.", now);
        }

        invitation.AcceptedAt = now;
        invitation.AcceptedBy = member!;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (WorkspaceResult.Success, id.Value);
    }

    public async Task<WorkspaceResult> RejectAsync(
        string? code, string userId, string? email, CancellationToken ct)
    {
        var hash = HashCode(code);
        if (hash is null || string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(email))
        {
            return WorkspaceResult.NotFound;
        }

        var projectId = await db.ProjectInvitations.Where(item => item.TokenHash == hash)
            .Select(item => (int?)item.ProjectId).SingleOrDefaultAsync(ct);
        if (projectId is null)
        {
            return WorkspaceResult.NotFound;
        }

        await using var transaction = await LockProjectAsync(projectId.Value, ct);
        var invitation = await db.ProjectInvitations.Include(item => item.Project)
            .SingleOrDefaultAsync(item => item.TokenHash == hash, ct);
        if (invitation is null || !ProjectInvitationRules.MatchesRecipient(invitation, email))
        {
            return WorkspaceResult.NotFound;
        }

        if (!ProjectInvitationRules.IsPending(invitation, DateTimeOffset.UtcNow))
        {
            return WorkspaceResult.Unavailable;
        }

        if (await ActiveMembers(projectId.Value).AnyAsync(member => member.UserId == userId, ct)
            && (!invitation.IncludeGroupMembership
                || await ActiveGroupMembers(invitation.Project.ProjectGroupId).AnyAsync(member => member.UserId == userId, ct)))
        {
            return WorkspaceResult.AlreadyMember;
        }

        // Persist the recipient's rejection and invalidate this specific code/link.
        // Existing project/group memberships are unchanged, including when a
        // current project member rejects an invitation to join the group.
        var now = DateTimeOffset.UtcNow;
        if (!ProjectInvitationRules.IsPending(invitation, now))
        {
            return WorkspaceResult.Unavailable;
        }

        invitation.RevokedAt = now;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return WorkspaceResult.Success;
    }

    internal Task<List<GroupMemberDisplay>> GetAvailableMembersAsync(int id, int groupId, CancellationToken ct) =>
        ActiveGroupMembers(groupId).Where(m => m.User.NormalizedUserName != null
            && !db.ProjectMembers.Any(p => p.ProjectId == id && p.UserId == m.UserId && p.RemovedAt == null))
            .OrderByDescending(m => m.IsManager).ThenBy(m => m.User.FullName)
            .Select(m => new GroupMemberDisplay(m.UserId, m.User.FullName, m.IsManager, m.JoinedAt))
            .ToListAsync(ct);

    public async Task<WorkspaceResult> AddGroupMembersAsync(
        int id, string userId, IReadOnlyList<string> memberUserIds, CancellationToken ct = default)
    {
        await using var transaction = await LockProjectAsync(id, ct);
        var leader = await FindLeaderAsync(id, userId, ct);
        if (leader is null) return WorkspaceResult.NotFound;
        if (IsReadOnly(leader.Project)) return WorkspaceResult.ReadOnly;

        var groupId = leader.Project.ProjectGroupId;
        if (!await ActiveGroupMembers(groupId).AnyAsync(m => m.UserId == userId
            && m.User.NormalizedUserName != null && m.Group.RosterConfirmed && m.Group.ArchivedAt == null, ct))
            return WorkspaceResult.InvalidRoster;
        if (await PeerEvaluationService.IsOpenAsync(db, id, ct)) return WorkspaceResult.EvaluationOpen;
        if (memberUserIds.Count is 0 or > MemberLimit) return WorkspaceResult.InvalidRoster;

        var candidates = await GetAvailableMembersAsync(id, groupId, ct);
        var selected = candidates.Where(m => memberUserIds.Contains(m.UserId)).ToList();
        if (selected.Count != memberUserIds.Count) return WorkspaceResult.InvalidRoster;
        if (await ActiveMembers(id).CountAsync(ct) + selected.Count > MemberLimit) return WorkspaceResult.Full;

        var formerMembers = await db.ProjectMembers.Where(m => m.ProjectId == id && m.RemovedAt != null
            && memberUserIds.Contains(m.UserId)).ToDictionaryAsync(m => m.UserId, ct);
        var now = DateTimeOffset.UtcNow;
        foreach (var candidate in selected)
        {
            if (!formerMembers.TryGetValue(candidate.UserId, out var member))
            {
                member = new ProjectMember { ProjectId = id, UserId = candidate.UserId };
                db.ProjectMembers.Add(member);
            }
            member.JoinedAt = now;
            member.RemovedAt = null;
            member.IsLeader = false;
            Log(leader, "MemberAdded", $"Added {candidate.Name} from the group to the project.", now);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return WorkspaceResult.Success;
    }

    public async Task<WorkspaceResult> RemoveAsync(int id, int memberId, string userId, CancellationToken ct)
    {
        await using var transaction = await LockProjectAsync(id, ct);
        var leader = await FindLeaderAsync(id, userId, ct);
        if (leader is null)
        {
            return WorkspaceResult.NotFound;
        }

        if (await ProjectTaskService.IsReadOnlyAsync(db, leader.Project, ct))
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
        if (!await ReleaseOpenAssignmentsAsync([member.Id], now, ct))
        {
            return WorkspaceResult.ReassignmentRequired;
        }

        member.RemovedAt = now;
        Log(leader, "MemberRemoved", $"Removed {member.User.FullName} from the project.", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return WorkspaceResult.Success;
    }

    internal async Task<bool> ReleaseOpenAssignmentsAsync(int[] memberIds, DateTimeOffset now, CancellationToken ct)
    {
        if (memberIds.Length == 0) return true;
        var open = db.TaskAssignments.Where(a => memberIds.Contains(a.ProjectMemberId)
            && a.UnassignedAt == null && a.Task.Status != ProjectTaskStatus.Done
            && !db.PeerEvaluations.Any(e => e.ProjectId == a.ProjectId && e.ClosedAt != null));
        if (await open.AnyAsync(a => !db.TaskAssignments.Any(other => other.ProjectId == a.ProjectId
            && other.ProjectTaskId == a.ProjectTaskId && other.ProjectMemberId != a.ProjectMemberId
            && other.UnassignedAt == null && other.Member.RemovedAt == null), ct))
            return false;

        foreach (var assignment in await open.ToListAsync(ct))
            assignment.UnassignedAt = now;
        return true;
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
            return archive ? WorkspaceResult.AlreadyArchived : WorkspaceResult.Success;
        }

        var evaluation = await db.PeerEvaluations.AsNoTracking().SingleOrDefaultAsync(e => e.ProjectId == id, ct);
        if (evaluation is { ClosedAt: null })
            return WorkspaceResult.EvaluationOpen;
        if (!archive && evaluation is null && await ActiveMembers(id).AnyAsync(m => m.Id != leader.Id, ct))
            return WorkspaceResult.EvaluationRequired;

        var now = DateTimeOffset.UtcNow;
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

    public async Task<WorkspaceResult> UnarchiveAsync(int id, string userId, CancellationToken ct)
    {
        await using var transaction = await LockProjectAsync(id, ct);
        var leader = await FindLeaderAsync(id, userId, ct);
        if (leader is null)
        {
            return WorkspaceResult.NotFound;
        }

        var project = leader.Project;
        if (!project.ArchivedAt.HasValue)
        {
            return WorkspaceResult.NotArchived;
        }

        if (await db.ProjectGroups.AnyAsync(group =>
            group.Id == project.ProjectGroupId && group.ArchivedAt != null, ct))
        {
            return WorkspaceResult.GroupArchived;
        }

        project.ArchivedAt = null;
        Log(leader, "ProjectUnarchived", "Unarchived the project.", DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return WorkspaceResult.Success;
    }

    private IQueryable<ProjectMember> ActiveMembers(int id) =>
        db.ProjectMembers.Where(item => item.ProjectId == id && item.RemovedAt == null);

    private IQueryable<GroupMember> ActiveGroupMembers(int groupId) =>
        db.GroupMembers.Where(item => item.GroupId == groupId && item.RemovedAt == null);

    private async Task<GroupInvitationAvailability> GetGroupInvitationAvailabilityAsync(
        ProjectGroup group, string inviterUserId, string recipientUserId, CancellationToken ct,
        DateTimeOffset? invitationCreatedAt = null)
    {
        var members = ActiveGroupMembers(group.Id);
        var membership = await db.GroupMembers.AsNoTracking()
            .Where(member => member.GroupId == group.Id && member.UserId == recipientUserId)
            .Select(member => new { member.RemovedAt }).SingleOrDefaultAsync(ct);
        var alreadyMember = membership is { RemovedAt: null };
        if (invitationCreatedAt is DateTimeOffset issuedAt
            && membership?.RemovedAt is DateTimeOffset removedAt && removedAt >= issuedAt)
        {
            return new(WorkspaceResult.Unavailable, false,
                "This invitation was issued before your latest departure from the group. Ask a current group manager for a new invitation.");
        }
        if (group.ArchivedAt.HasValue)
        {
            return new(WorkspaceResult.Unavailable, alreadyMember,
                "This group is archived. You can reject the invitation or wait for a group manager to restore it.");
        }
        if (!group.RosterConfirmed)
        {
            return new(WorkspaceResult.Unavailable, alreadyMember,
                "A group manager must confirm this group's roster before you can join it. You can reject the invitation or try again later.");
        }
        if (!await members.AnyAsync(member => member.UserId == inviterUserId && member.IsManager, ct))
        {
            return new(WorkspaceResult.Unavailable, alreadyMember,
                "The sender is no longer a current group manager. Ask a current manager for a new invitation, or reject this one.");
        }
        if (!alreadyMember && await members.CountAsync(ct) >= GroupLimits.MemberLimit)
        {
            return new(WorkspaceResult.Full, false,
                $"This group has reached its {GroupLimits.MemberLimit}-member limit. You can reject the invitation or try again later.");
        }
        return new(WorkspaceResult.Success, alreadyMember, null);
    }

    private sealed record GroupInvitationAvailability(WorkspaceResult Result, bool AlreadyMember, string? Reason);

    private Task<ProjectMember?> FindLeaderAsync(int id, string userId, CancellationToken ct) =>
        ActiveMembers(id).Include(item => item.Project)
            .SingleOrDefaultAsync(item => item.UserId == userId && item.IsLeader, ct);

    // Group operations, project writes, and account deletion share this lock order.
    // Project membership remains independent even though its writes coordinate with the group.
    internal async Task<IDbContextTransaction> LockProjectAsync(int id, CancellationToken ct)
    {
        var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var groupId = await db.Projects.AsNoTracking().Where(project => project.Id == id)
                .Select(project => (int?)project.ProjectGroupId).SingleOrDefaultAsync(ct);
            if (groupId is int currentGroupId)
            {
                await GroupLocks.LockAsync(db, currentGroupId, ct);
            }
            await GroupLocks.LockProjectAsync(db, id, ct);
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
        ProjectInvitationRules.IsPending(invitation, now);

    private static string? HashCode(string? code) => InvitationCodeParser.IsCode(code)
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
    EvaluationRequired,
    Unavailable,
    RecipientNotRegistered,
    ProjectDeadlinePassed,
    AlreadyArchived,
    NotArchived,
    GroupArchived,
    InvalidRoster
}

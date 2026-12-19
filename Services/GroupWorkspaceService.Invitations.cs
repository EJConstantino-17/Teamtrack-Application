using System.Data;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Models;

namespace TeamTrack.Services;

public sealed partial class GroupWorkspaceService
{
    public async Task<(GroupOperationResult Result, string? Email)> InviteAsync(
        int id, string userId, string normalizedRecipient, CancellationToken ct = default)
    {
        string? email = null;
        var result = await ManagerOperationAsync(id, userId, async (group, choice) =>
        {
            if (group.ArchivedAt.HasValue) return new(GroupStatus.Archived);
            if (!group.RosterConfirmed) return new(GroupStatus.NeedsRosterReview);
            if (choice.MemberCount >= GroupLimits.MemberLimit) return new(GroupStatus.Full);

            var account = await db.Users.AsNoTracking().SingleOrDefaultAsync(user =>
                user.NormalizedEmail == normalizedRecipient && user.NormalizedUserName != null, ct)
                ?? await db.Users.AsNoTracking().SingleOrDefaultAsync(user =>
                    user.NormalizedUserName == normalizedRecipient, ct);
            if (account is null || string.IsNullOrWhiteSpace(account.Email))
                return new(GroupStatus.InvalidInput, "Enter the email or username of a registered teammate.");
            if (choice.Members.Any(member => member.UserId == account.Id))
                return new(GroupStatus.InvalidInput, "This teammate is already in the group.");

            var managerId = await db.GroupMembers.Where(m => m.GroupId == id && m.UserId == userId)
                .Select(m => m.Id).SingleAsync(ct);
            var existing = await db.GroupInvitations.SingleOrDefaultAsync(i =>
                i.InvitedById == managerId && i.RecipientId == account.Id, ct);
            var now = DateTimeOffset.UtcNow;
            if (existing?.ExpiresAt > now)
                return new(GroupStatus.InvalidInput, "This teammate already has a pending invitation in My Tracks.");

            // A stale inbox form must never accept a replacement invitation.
            if (existing is not null)
            {
                db.GroupInvitations.Remove(existing);
                await db.SaveChangesAsync(ct);
            }
            db.GroupInvitations.Add(new GroupInvitation
            {
                InvitedById = managerId, RecipientId = account.Id, ExpiresAt = now.AddDays(7)
            });
            email = account.Email;
            return new(GroupStatus.Success, GroupId: id);
        }, ct);
        if (result.Status == GroupStatus.Conflict)
            return (new(GroupStatus.Conflict, "Could not save the invitation. Refresh the group and try again."), null);
        return (result, result.Succeeded ? email : null);
    }

    private IQueryable<GroupInvitation> PendingFor(string userId) =>
        db.GroupInvitations.Where(i => i.RecipientId == userId && i.ExpiresAt > DateTimeOffset.UtcNow
            && i.InvitedBy.RemovedAt == null && i.InvitedBy.IsManager
            && i.InvitedBy.Group.ArchivedAt == null && i.InvitedBy.Group.RosterConfirmed);

    public Task<List<GroupInvitationPreview>> GetInvitationsAsync(string userId, CancellationToken ct) =>
        PendingFor(userId).OrderBy(i => i.ExpiresAt).Select(i => new GroupInvitationPreview(
            i.Id, i.InvitedBy.Group.Name, i.InvitedBy.User.FullName, i.ExpiresAt)).ToListAsync(ct);

    public Task<GroupOperationResult> RespondAsync(int invitationId, string userId, bool accept, CancellationToken ct = default)
        => ExecuteAsync(async () =>
        {
            var groupId = await PendingFor(userId).Where(i => i.Id == invitationId)
                .Select(i => (int?)i.InvitedBy.GroupId).SingleOrDefaultAsync(ct);
            if (groupId is not int id) return new(GroupStatus.NotFound);

            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await GroupLocks.LockAsync(db, id, ct);
            var invitation = await PendingFor(userId).SingleOrDefaultAsync(i => i.Id == invitationId
                && i.InvitedBy.GroupId == id, ct);
            if (invitation is null || await LockLiveUserAsync(userId, ct) is null)
                return new(GroupStatus.NotFound);

            if (accept)
            {
                var roster = db.GroupMembers.Where(m => m.GroupId == id);
                var member = await roster.SingleOrDefaultAsync(m => m.UserId == userId, ct);
                if (member is not { RemovedAt: null })
                {
                    if (await roster.CountAsync(m => m.RemovedAt == null, ct) >= GroupLimits.MemberLimit)
                        return new(GroupStatus.Full);
                    if (member is null)
                    {
                        member = new GroupMember { GroupId = id, UserId = userId };
                        db.GroupMembers.Add(member);
                    }
                    member.JoinedAt = DateTimeOffset.UtcNow;
                    member.RemovedAt = null;
                    member.IsManager = false;
                    await JoinExistingProjectsAsync(id, userId, member.JoinedAt, ct);
                }
            }
            db.GroupInvitations.Remove(invitation);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new(GroupStatus.Success, GroupId: id);
        });

    private async Task JoinExistingProjectsAsync(int groupId, string userId, DateTimeOffset now, CancellationToken ct)
    {
        // The group lock and serializable transaction cover the roster checks through SaveChanges.
        // A prior removal requires the project leader to explicitly add the member back.
        var projectIds = await db.Projects
            .Where(p => p.ProjectGroupId == groupId && p.CompletedAt == null && p.ArchivedAt == null
                && !db.ProjectMembers.Any(m => m.ProjectId == p.Id && m.UserId == userId)
                && !db.PeerEvaluations.Any(e => e.ProjectId == p.Id && e.ClosedAt == null)
                && db.ProjectMembers.Count(m => m.ProjectId == p.Id && m.RemovedAt == null)
                    < ProjectWorkspaceService.MemberLimit)
            .Select(p => p.Id).ToListAsync(ct);

        var workspace = new ProjectWorkspaceService(db);
        foreach (var projectId in projectIds)
        {
            var member = new ProjectMember { ProjectId = projectId, UserId = userId, JoinedAt = now };
            db.ProjectMembers.Add(member);
            workspace.Log(member, "MemberAdded", "Joined the project by accepting a group invitation.", now);
        }
    }

    private Task ClearGroupInvitationsAsync(int id, CancellationToken ct, string? userId = null) =>
        db.GroupInvitations.Where(i => i.InvitedBy.GroupId == id &&
            (userId == null || i.RecipientId == userId || i.InvitedBy.UserId == userId)).ExecuteDeleteAsync(ct);
}

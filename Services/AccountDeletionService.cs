using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;

namespace TeamTrack.Services;

public sealed class AccountDeletionService(
    IServiceScopeFactory scopeFactory,
    ILogger<AccountDeletionService> logger) : IAccountDeletionService
{
    public async Task<AccountDeletionEligibility> GetEligibilityAsync(
        string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return new(false, false, Array.Empty<AccountDeletionBlocker>());
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await db.Users.SingleOrDefaultAsync(item => item.Id == userId, ct);
        if (user is null)
        {
            return new(false, false, Array.Empty<AccountDeletionBlocker>());
        }

        return new(true, await users.HasPasswordAsync(user), await GetBlockersAsync(db, userId, ct));
    }

    public async Task<AccountDeletionResult> DeleteAsync(
        string userId, AccountDeletionRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return new(AccountDeletionStatus.NotFound);
        }

        if (!request.ConfirmDeletion)
        {
            return new(AccountDeletionStatus.ConfirmationRequired);
        }

        // A private scope prevents rolled-back tracked entities from leaking into the
        // page's DbContext/UserManager when the page displays an error and is submitted again.
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        try
        {
            var snapshot = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId, ct);
            if (snapshot is null)
            {
                return new(AccountDeletionStatus.NotFound);
            }

            var lockedProjectIds = await GetProjectIdsAsync(db, snapshot, ct);
            var lockedGroupIds = await GetGroupIdsAsync(db, snapshot, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

            var accountLock = "TeamTrack:AccountDeletion:"
                + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId)));
            await LockAsync(db, accountLock, ct);
            foreach (var id in lockedGroupIds)
            {
                await GroupLocks.LockAsync(db, id, ct);
            }
            foreach (var id in lockedProjectIds)
            {
                // Share the existing workspace lock names, always in ascending ID order.
                await LockAsync(db, $"TeamTrack:Project:{id}", ct);
            }

            // Hold the account row until commit. New FK references cannot be inserted
            // while its history references are being moved and its credentials deleted.
            var user = await db.Users.FromSqlInterpolated($"""
                SELECT * FROM [AspNetUsers] WITH (XLOCK, HOLDLOCK) WHERE [Id] = {userId}
                """).SingleOrDefaultAsync(ct);
            if (user is null)
            {
                return new(AccountDeletionStatus.NotFound);
            }

            // Never trust the GET page's eligibility, password requirement, or form state.
            if (await users.HasPasswordAsync(user)
                && (string.IsNullOrEmpty(request.Password)
                    || !await users.CheckPasswordAsync(user, request.Password)))
            {
                return new(AccountDeletionStatus.InvalidPassword);
            }

            var currentProjectIds = await GetProjectIdsAsync(db, user, ct);
            var currentGroupIds = await GetGroupIdsAsync(db, user, ct);
            if (currentProjectIds.Except(lockedProjectIds).Any() || currentGroupIds.Except(lockedGroupIds).Any())
            {
                // Membership, group ownership, or an invitation changed while locks
                // were being acquired. Start over on a fresh request instead of using stale checks.
                return new(AccountDeletionStatus.Conflict);
            }

            var blockers = await GetBlockersAsync(db, userId, ct);
            if (blockers.Count != 0)
            {
                return new(AccountDeletionStatus.Blocked, blockers);
            }

            var members = await db.ProjectMembers.Include(item => item.Project)
                .Where(item => item.UserId == userId).ToListAsync(ct);
            var groups = await db.ProjectGroups.Where(item => item.CreatedById == userId).ToListAsync(ct);
            var groupMembers = await db.GroupMembers.Include(item => item.Group)
                .Where(item => item.UserId == userId).ToListAsync(ct);
            var invitations = await PendingInvitations(db, user).ToListAsync(ct);
            db.GroupInvitations.RemoveRange(await db.GroupInvitations.Where(invitation =>
                invitation.RecipientId == userId || invitation.InvitedBy.UserId == userId).ToListAsync(ct));
            var now = DateTimeOffset.UtcNow;

            // Revoking received invitations also prevents a later new registration with
            // this email from inheriting codes issued to the deleted account.
            foreach (var invitation in invitations)
            {
                invitation.RevokedAt = now;
            }

            var departingMemberIds = members.Where(item => item.RemovedAt is null
                    && item.Project.CompletedAt is null && item.Project.ArchivedAt is null)
                .Select(item => item.Id).ToArray();
            if (departingMemberIds.Length != 0)
            {
                var assignments = await db.TaskAssignments.Where(item =>
                    departingMemberIds.Contains(item.ProjectMemberId)
                    && !db.PeerEvaluations.Any(e => e.ProjectId == item.ProjectId && e.ClosedAt != null)
                    && item.UnassignedAt == null && item.Task.Status != ProjectTaskStatus.Done).ToListAsync(ct);
                foreach (var assignment in assignments)
                {
                    assignment.UnassignedAt = now;
                }
            }

            foreach (var membership in groupMembers.Where(item => item.IsManager && item.RemovedAt is null))
            {
                if (!await db.GroupMembers.AnyAsync(other => other.GroupId == membership.GroupId
                    && other.UserId != userId && other.RemovedAt == null && other.User.NormalizedUserName != null, ct))
                {
                    membership.Group.ArchivedAt ??= now;
                }
            }

            if (members.Count != 0 || groups.Count != 0 || groupMembers.Count != 0)
            {
                var historyIdentity = AccountDeletionRules.CreateHistoryIdentity();
                // This credential-less history row deliberately bypasses registration
                // validation. Normal registration and its unique-email rules are unchanged.
                db.Users.Add(historyIdentity);
                foreach (var group in groups)
                {
                    group.CreatedBy = historyIdentity;
                    group.CreatedById = historyIdentity.Id;
                }

                foreach (var member in members)
                {
                    if (member.RemovedAt is null)
                    {
                        db.ProjectActivities.Add(new ProjectActivity
                        {
                            ProjectId = member.ProjectId,
                            ActorMemberId = member.Id,
                            EventType = "AccountDeleted",
                            Description = "Deleted their account. Shared project history was retained.",
                            OccurredAt = now
                        });
                    }

                    member.User = historyIdentity;
                    member.UserId = historyIdentity.Id;
                    member.RemovedAt ??= now;
                    member.IsLeader = false;
                }

                foreach (var membership in groupMembers)
                {
                    membership.User = historyIdentity;
                    membership.UserId = historyIdentity.Id;
                    membership.RemovedAt ??= now;
                    membership.IsManager = false;
                }
            }

            // First move required domain references, including the permanent group roster.
            // Keep their member/group IDs
            // so deliverables, evaluations, assignments, and append-only activities survive.
            await db.SaveChangesAsync(ct);

            // Uses the same scoped DbContext and transaction. Standard Identity cascade
            // removes this original user's roles, claims, logins, and tokens, not team records.
            var result = await users.DeleteAsync(user);
            if (!result.Succeeded)
            {
                logger.LogWarning("Account deletion was refused by the Identity store ({ErrorCodes}).",
                    string.Join(", ", result.Errors.Select(error => error.Code)));
                return new(AccountDeletionStatus.Conflict);
            }

            await transaction.CommitAsync(ct);
            return new(AccountDeletionStatus.Succeeded);
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(exception, "Account deletion did not complete normally.");
            return new(AccountDeletionStatus.Failed);
        }
        catch (SqlException exception)
        {
            logger.LogWarning(exception, "Account deletion could not acquire or complete its database operation.");
            return new(exception.Number is 1205 or 1222 or 51001 or -2
                ? AccountDeletionStatus.Conflict : AccountDeletionStatus.Failed);
        }
    }

    private static async Task<IReadOnlyList<AccountDeletionBlocker>> GetBlockersAsync(
        ApplicationDbContext db, string userId, CancellationToken ct)
    {
        var responsibilities = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null)
            .Select(member => new AccountProjectResponsibility(
                member.ProjectId,
                member.Project.Title,
                true,
                member.IsLeader,
                member.Project.CompletedAt.HasValue || member.Project.ArchivedAt.HasValue,
                db.ProjectMembers.Count(other => other.ProjectId == member.ProjectId && other.RemovedAt == null),
                db.PeerEvaluations.Any(evaluation => evaluation.ProjectId == member.ProjectId
                    && evaluation.ClosedAt == null),
                db.TaskAssignments.Count(assignment => assignment.ProjectId == member.ProjectId
                    && assignment.ProjectMemberId == member.Id && assignment.UnassignedAt == null
                    && assignment.Task.Status != ProjectTaskStatus.Done
                    && !db.PeerEvaluations.Any(e => e.ProjectId == member.ProjectId && e.ClosedAt != null)
                    && !db.TaskAssignments.Any(other => other.ProjectId == member.ProjectId
                        && other.ProjectTaskId == assignment.ProjectTaskId
                        && other.ProjectMemberId != member.Id && other.UnassignedAt == null
                        && other.Member.RemovedAt == null))))
            .ToListAsync(ct);

        var blockers = AccountDeletionRules.GetBlockers(responsibilities).ToList();
        var managedGroups = await db.GroupMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null && member.IsManager
                && db.GroupMembers.Any(other => other.GroupId == member.GroupId && other.UserId != userId
                    && other.RemovedAt == null && other.User.NormalizedUserName != null)
                && !db.GroupMembers.Any(other => other.GroupId == member.GroupId && other.UserId != userId
                    && other.RemovedAt == null && other.IsManager && other.User.NormalizedUserName != null))
            .Select(member => new { member.GroupId, member.Group.Name }).ToListAsync(ct);
        foreach (var group in managedGroups.OrderBy(group => group.GroupId))
        {
            blockers.Add(new(0, group.Name, AccountDeletionBlockerKind.TransferGroupManagement,
                "Transfer group management to another current member before deleting your account, including for an archived group.")
                { GroupId = group.GroupId });
        }

        var soleManagedGroupsWithActiveProjects = await db.GroupMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null && member.IsManager
                && !db.GroupMembers.Any(other => other.GroupId == member.GroupId && other.UserId != userId
                    && other.RemovedAt == null && other.User.NormalizedUserName != null)
                && db.Projects.Any(project => project.ProjectGroupId == member.GroupId
                    && project.CompletedAt == null && project.ArchivedAt == null))
            .Select(member => new { member.GroupId, member.Group.Name }).ToListAsync(ct);
        foreach (var group in soleManagedGroupsWithActiveProjects.OrderBy(group => group.GroupId))
        {
            blockers.Add(new(0, group.Name, AccountDeletionBlockerKind.TransferGroupManagement,
                "This group still has active projects. Ask their project leaders to complete or archive them before leaving it without a manager.")
                { GroupId = group.GroupId });
        }

        return blockers;
    }

    private static IQueryable<ProjectInvitation> PendingInvitations(
        ApplicationDbContext db, ApplicationUser user)
    {
        var normalizedEmail = string.IsNullOrWhiteSpace(user.Email) ? null : user.Email.Trim().ToUpperInvariant();
        return db.ProjectInvitations.Where(invitation => invitation.AcceptedAt == null
            && invitation.RevokedAt == null
            && (invitation.InvitedBy.UserId == user.Id
                || (normalizedEmail != null && invitation.RecipientEmail != null
                    && invitation.RecipientEmail.Trim().ToUpper() == normalizedEmail)));
    }

    private static Task<List<int>> GetProjectIdsAsync(
        ApplicationDbContext db, ApplicationUser user, CancellationToken ct) =>
        db.ProjectMembers.Where(member => member.UserId == user.Id).Select(member => member.ProjectId)
            .Union(db.Projects.Where(project => project.Group.CreatedById == user.Id).Select(project => project.Id))
            .Union(PendingInvitations(db, user).Select(invitation => invitation.ProjectId))
            .OrderBy(id => id).ToListAsync(ct);

    private static Task<List<int>> GetGroupIdsAsync(
        ApplicationDbContext db, ApplicationUser user, CancellationToken ct) =>
        db.GroupMembers.Where(member => member.UserId == user.Id).Select(member => member.GroupId)
            .Union(db.ProjectGroups.Where(group => group.CreatedById == user.Id).Select(group => group.Id))
            .Union(db.ProjectMembers.Where(member => member.UserId == user.Id).Select(member => member.Project.ProjectGroupId))
            .Union(PendingInvitations(db, user).Select(invitation => invitation.Project.ProjectGroupId))
            .Union(db.GroupInvitations.Where(invitation => invitation.RecipientId == user.Id)
                .Select(invitation => invitation.InvitedBy.GroupId))
            .OrderBy(id => id).ToListAsync(ct);

    private static Task<int> LockAsync(ApplicationDbContext db, string resource, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = {resource},
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
            IF @result < 0 THROW 51001, 'Could not lock the account deletion workflow.', 1;
            """, ct);
}

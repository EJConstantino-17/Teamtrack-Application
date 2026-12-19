using System.ComponentModel.DataAnnotations;
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;

namespace TeamTrack.Services;

public sealed partial class GroupWorkspaceService(ApplicationDbContext db)
{
    public async Task<IReadOnlyList<GroupChoice>> GetChoicesAsync(string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)
            || !await db.Users.AnyAsync(user => user.Id == userId && user.NormalizedUserName != null, ct))
        {
            return [];
        }

        var groups = await VisibleGroups(userId).AsNoTracking()
            .OrderBy(group => group.Name).ThenBy(group => group.Id).ToListAsync(ct);
        var choices = new List<GroupChoice>();
        foreach (var group in groups)
        {
            var choice = await BuildChoiceAsync(group, userId, ct);
            if (choice.Members.Any(member => member.UserId == userId))
            {
                choices.Add(choice);
            }
        }

        return choices;
    }

    public async Task<GroupDetailsViewModel?> GetDetailsAsync(int groupId, string userId, CancellationToken ct = default)
    {
        var group = await VisibleGroups(userId).AsNoTracking().SingleOrDefaultAsync(item => item.Id == groupId, ct);
        if (group is null)
        {
            return null;
        }

        var choice = await BuildChoiceAsync(group, userId, ct);
        if (!choice.Members.Any(member => member.UserId == userId))
        {
            return null;
        }

        // Group membership grants no implicit access to existing project content.
        var projects = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null
                && member.Project.ProjectGroupId == groupId)
            .OrderBy(member => member.Project.Title)
            .Select(member => new GroupProjectLink(member.ProjectId, member.Project.Title, member.IsLeader)).ToListAsync(ct);
        return new(choice, userId, projects);
    }

    public Task<List<FormerGroup>> GetFormerGroupsAsync(string userId, CancellationToken ct = default) =>
        db.GroupMembers.Where(m => m.UserId == userId && m.RemovedAt != null
                && !db.ProjectMembers.Any(p => p.Project.ProjectGroupId == m.GroupId
                    && p.UserId == userId && p.RemovedAt == null))
            .OrderByDescending(m => m.RemovedAt)
            .Select(m => new FormerGroup(m.GroupId, m.Group.Name, m.RemovedAt!.Value)).ToListAsync(ct);

    public async Task<IReadOnlyList<TrackGroup>> GetTracksAsync(string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)
            || !await db.Users.AsNoTracking().AnyAsync(user => user.Id == userId && user.NormalizedUserName != null, ct))
        {
            return [];
        }

        var choices = (await GetChoicesAsync(userId, ct)).ToDictionary(group => group.Id);
        var projects = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null)
            .Select(member => new
            {
                GroupId = member.Project.ProjectGroupId,
                Name = member.Project.Group.Name,
                GroupArchived = member.Project.Group.ArchivedAt.HasValue,
                Project = new TrackProject(member.ProjectId, member.Project.Title, member.IsLeader,
                    member.Project.CompletedAt.HasValue, member.Project.ArchivedAt.HasValue, member.Project.TargetEndDate)
            }).ToListAsync(ct);
        var result = new List<TrackGroup>();
        foreach (var rows in projects.GroupBy(row => row.GroupId))
        {
            var first = rows.First();
            choices.Remove(rows.Key, out var roster);
            result.Add(new(rows.Key, roster?.Name ?? first.Name, roster?.IsArchived ?? first.GroupArchived, roster,
                rows.Select(row => row.Project).OrderBy(project => project.Title, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(project => project.Id).ToList()));
        }
        // Include empty groups and groups whose roster members have no project access yet.
        result.AddRange(choices.Values.Select(group => new TrackGroup(group.Id, group.Name, group.IsArchived, group, [])));
        return result.OrderBy(group => group.IsArchived).ThenBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Id).ToList();
    }

    public Task<GroupOperationResult> CreateGroupAsync(
        CreateGroupInput input, string userId, CancellationToken ct = default) => ExecuteAsync(async () =>
    {
        var error = GroupNameRules.Validate(input.GroupName);
        if (string.IsNullOrWhiteSpace(userId) || error is not null)
        {
            return new(GroupStatus.InvalidInput, error ?? "Sign in again before creating a group.");
        }
        var name = GroupNameRules.Normalize(input.GroupName);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await GroupLocks.LockCreatorNamesAsync(db, userId, ct);
        var creator = await LockLiveUserAsync(userId, ct);
        if (creator is null)
        {
            return new(GroupStatus.Forbidden, "Your account is no longer available. Sign in again.");
        }
        var duplicate = await db.ProjectGroups.AsNoTracking()
            .Where(item => item.CreatedById == userId && item.NormalizedName == name)
            .OrderBy(item => item.Id).FirstOrDefaultAsync(ct);
        if (duplicate is not null)
        {
            return new(GroupStatus.DuplicateName,
                $"You already created a group named ‘{duplicate.Name}’. Use the existing group or choose a different name.",
                ExistingGroupId: duplicate.Id);
        }
        var joinedMatch = await VisibleGroups(userId).AsNoTracking()
            .Where(item => item.CreatedById != userId && item.NormalizedName == name)
            .OrderBy(item => item.Id).FirstOrDefaultAsync(ct);
        if (joinedMatch is not null && !input.ConfirmSeparateGroup)
        {
            return new(GroupStatus.ConfirmSeparateGroup,
                "You already belong to a group with this name. Open it, or confirm that you want a separate group.",
                ExistingGroupId: joinedMatch.Id);
        }
        var group = new ProjectGroup
        {
            Name = name, CreatedById = userId, NormalizedName = name, RosterConfirmed = true
        };
        db.ProjectGroups.Add(group);
        db.GroupMembers.Add(new GroupMember
        {
            Group = group, UserId = userId, IsManager = true, JoinedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(GroupStatus.Success, GroupId: group.Id);
    });

    public Task<GroupOperationResult> CreateProjectAsync(
        CreateProjectInput input, string userId, CancellationToken ct = default) => ExecuteAsync(async () =>
    {
        var errors = new List<ValidationResult>();
        if (string.IsNullOrWhiteSpace(userId)
            || !Validator.TryValidateObject(input, new ValidationContext(input), errors, true)
            || input.GroupId is not int groupId || groupId <= 0)
        {
            return new(GroupStatus.InvalidInput, errors.FirstOrDefault()?.ErrorMessage ?? "Create or choose a group first.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await GroupLocks.LockAsync(db, groupId, ct);
        var group = await VisibleGroups(userId).SingleOrDefaultAsync(item => item.Id == groupId, ct);
        if (group is null)
        {
            return new(GroupStatus.NotFound, "That group is not available to your account.");
        }
        var choice = await BuildChoiceAsync(group, userId, ct);
        if (!choice.IsManager)
        {
            return new(GroupStatus.Forbidden, "Only the current group leader can create projects in this group.");
        }
        if (group.ArchivedAt.HasValue)
        {
            return new(GroupStatus.Archived, "Restore this group before creating a project.", group.Id);
        }
        if (!group.RosterConfirmed)
        {
            return new(GroupStatus.NeedsRosterReview,
                "Review and confirm the group's current roster before creating a project.", group.Id);
        }
        var roster = choice.Members;
        if (roster.Count is 0 or > GroupLimits.MemberLimit)
        {
            return new(GroupStatus.Full, $"A project can include up to {GroupLimits.MemberLimit} active group members.", group.Id);
        }
        foreach (var person in roster.OrderBy(member => member.UserId, StringComparer.Ordinal))
        {
            if (await LockLiveUserAsync(person.UserId, ct) is null)
            {
                return new(GroupStatus.Conflict, "The group roster changed. Refresh and try again.");
            }
        }
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Group = group, Title = input.Title.Trim(), Description = input.Description.Trim(),
            StartDate = input.StartDate!.Value, TargetEndDate = input.TargetEndDate!.Value
        };
        foreach (var person in roster)
        {
            var member = new ProjectMember
            {
                Project = project, UserId = person.UserId, IsLeader = person.UserId == userId, JoinedAt = now
            };
            db.ProjectMembers.Add(member);
            AddActivity(member, member.IsLeader ? "ProjectCreated" : "GroupMemberIncluded",
                member.IsLeader ? "Created the project and joined as leader."
                    : "Joined the new project from the group's current roster.", now);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(GroupStatus.Success, GroupId: group.Id, ProjectId: project.Id);
    });

    public Task<GroupOperationResult> ConfirmRosterAsync(
        int id, IReadOnlyCollection<string> memberUserIds, string userId, CancellationToken ct = default) =>
        ManagerOperationAsync(id, userId, async (group, choice) =>
        {
            if (group.RosterConfirmed)
            {
                return new(GroupStatus.Conflict, "The roster was already confirmed. Use the member controls for later changes.");
            }

            if (group.ArchivedAt.HasValue)
            {
                return new(GroupStatus.Archived, "Restore the group before confirming its roster.");
            }

            var selected = memberUserIds.Where(value => !string.IsNullOrWhiteSpace(value)).ToHashSet(StringComparer.Ordinal);
            if (selected.Count is 0 or > GroupLimits.MemberLimit)
            {
                return new(GroupStatus.Full, $"Select between 1 and {GroupLimits.MemberLimit} current members, including the group manager.");
            }

            if (selected.Except(choice.Members.Select(member => member.UserId), StringComparer.Ordinal).Any()
                || choice.Members.Where(member => member.IsManager).Any(member => !selected.Contains(member.UserId)))
            {
                return new(GroupStatus.InvalidInput, "Select current roster candidates and keep the group manager included.");
            }

            foreach (var selectedId in selected.OrderBy(value => value, StringComparer.Ordinal))
            {
                if (await LockLiveUserAsync(selectedId, ct) is null)
                {
                    return new(GroupStatus.Conflict, "A selected account is no longer available. Refresh the roster.");
                }
            }

            var existing = await db.GroupMembers.Where(member => member.GroupId == id).ToListAsync(ct);
            var now = DateTimeOffset.UtcNow;
            foreach (var candidate in choice.Members)
            {
                var member = existing.SingleOrDefault(item => item.UserId == candidate.UserId);
                if (member is null)
                {
                    member = new GroupMember
                    {
                        GroupId = id, UserId = candidate.UserId, JoinedAt = candidate.JoinedAt
                    };
                    db.GroupMembers.Add(member);
                }

                member.IsManager = selected.Contains(candidate.UserId) && candidate.IsManager;
                member.RemovedAt = selected.Contains(candidate.UserId) ? null : now;
            }

            group.RosterConfirmed = true;
            return new(GroupStatus.Success, "Group roster confirmed. New projects will include these active members.", id);
        }, ct);

    public Task<GroupOperationResult> RenameAsync(int id, string? name, string userId, CancellationToken ct = default) =>
        ManagerOperationAsync(id, userId, async (group, _) =>
        {
            var error = GroupNameRules.Validate(name);
            if (error is not null)
            {
                return new(GroupStatus.InvalidInput, error);
            }

            var normalized = GroupNameRules.Normalize(name);
            await GroupLocks.LockCreatorNamesAsync(db, group.CreatedById, ct);
            if (await db.ProjectGroups.AnyAsync(other => other.Id != id
                && other.CreatedById == group.CreatedById && other.NormalizedName == normalized, ct))
            {
                return new(GroupStatus.DuplicateName, "Another group from this creator already uses that name. Choose a different name.");
            }

            group.Name = normalized;
            group.NormalizedName = normalized;
            group.HasLegacyNameConflict = false;
            return new(GroupStatus.Success, "Group name updated. Existing projects still belong to the same group.", id);
        }, ct);

    public Task<GroupOperationResult> TransferManagementAsync(
        int id, string? successorUserId, string userId, CancellationToken ct = default) =>
        ManagerOperationAsync(id, userId, async (group, _) =>
        {
            if (!group.RosterConfirmed)
            {
                return new(GroupStatus.NeedsRosterReview, "Confirm the group roster before transferring management.");
            }

            var members = await db.GroupMembers.Where(member => member.GroupId == id && member.RemovedAt == null).ToListAsync(ct);
            var successor = members.SingleOrDefault(member => member.UserId == successorUserId);
            var actor = members.SingleOrDefault(member => member.UserId == userId && member.IsManager);
            if (successor is null || actor is null || successor.UserId == userId
                || await LockLiveUserAsync(successor.UserId, ct) is null)
            {
                return new(GroupStatus.InvalidInput, "Select another current group member.");
            }

            actor.IsManager = false;
            successor.IsManager = true;
            await ClearGroupInvitationsAsync(id, ct);
            return new(GroupStatus.Success, "Group management transferred. Project leadership has not changed.", id);
        }, ct);

    public Task<GroupOperationResult> RemoveMemberAsync(
        int id, string? memberUserId, string userId, CancellationToken ct = default) =>
        ManagerOperationAsync(id, userId, async (group, _) =>
        {
            if (!group.RosterConfirmed)
            {
                return new(GroupStatus.NeedsRosterReview, "Confirm the group roster before using member controls.");
            }

            var member = await db.GroupMembers.SingleOrDefaultAsync(item => item.GroupId == id
                && item.UserId == memberUserId && item.RemovedAt == null, ct);
            if (member is null)
            {
                return new(GroupStatus.NotFound, "That person is no longer an active group member.");
            }

            if (member.IsManager || member.UserId == userId)
            {
                return new(GroupStatus.TransferRequired, "Transfer group management before the current manager leaves.");
            }

            return await DepartAsync(member, false, ct);
        }, ct);

    public Task<GroupOperationResult> LeaveAsync(int id, string userId, CancellationToken ct = default) => ExecuteAsync(async () =>
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await GroupLocks.LockAsync(db, id, ct);
        var group = await db.ProjectGroups.SingleOrDefaultAsync(item => item.Id == id, ct);
        var member = await db.GroupMembers.SingleOrDefaultAsync(item => item.GroupId == id
            && item.UserId == userId && item.RemovedAt == null, ct);
        if (group is null || member is null || await LockLiveUserAsync(userId, ct) is null)
        {
            return new(GroupStatus.NotFound, "This group is not available to your account.");
        }

        if (!group.RosterConfirmed)
        {
            return new(GroupStatus.NeedsRosterReview, "Ask the group manager to review the roster first.");
        }

        var otherMembers = await db.GroupMembers.Where(item => item.GroupId == id && item.UserId != userId
            && item.RemovedAt == null && item.User.NormalizedUserName != null).ToListAsync(ct);
        if (member.IsManager && otherMembers.Count > 0 && !otherMembers.Any(item => item.IsManager))
        {
            return new(GroupStatus.TransferRequired, "Transfer group management to another member before leaving.");
        }

        if (otherMembers.Count == 0 && await HasActiveProjectsAsync(id, ct))
        {
            return new(GroupStatus.ActiveProjects, "Ask the project leaders to complete or archive all active projects before leaving the group empty.");
        }
        var result = await DepartAsync(member, true, ct);
        if (!result.Succeeded) return result;
        if (otherMembers.Count == 0)
        {
            group.ArchivedAt ??= member.RemovedAt;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    });

    // Both callers hold the group lock and commit the entire departure together.
    private async Task<GroupOperationResult> DepartAsync(GroupMember member, bool voluntary, CancellationToken ct)
    {
        var memberships = await db.ProjectMembers.Include(m => m.Project)
            .Where(m => m.UserId == member.UserId && m.RemovedAt == null && m.Project.ProjectGroupId == member.GroupId)
            .OrderBy(m => m.ProjectId).ToListAsync(ct);
        var ids = memberships.Select(m => m.ProjectId).ToArray();
        if (await db.PeerEvaluations.AnyAsync(e => ids.Contains(e.ProjectId) && e.ClosedAt == null, ct))
            return new(GroupStatus.Conflict, "Close the open peer evaluation before changing group membership.");

        var led = memberships.Where(m => m.IsLeader).Select(m => m.ProjectId).ToArray();
        var successors = await db.ProjectMembers.Where(m => led.Contains(m.ProjectId) && m.RemovedAt == null
                && m.UserId != member.UserId && db.GroupMembers.Any(g => g.GroupId == member.GroupId
                    && g.UserId == m.UserId && g.IsManager && g.RemovedAt == null))
            .ToDictionaryAsync(m => m.ProjectId, ct);
        if (memberships.Any(m => m.IsLeader && !ProjectWorkspaceService.IsReadOnly(m.Project)
                && !successors.ContainsKey(m.ProjectId)))
            return new(GroupStatus.TransferRequired, "Transfer project leadership first for projects where the group leader is not a member.");

        var now = DateTimeOffset.UtcNow;
        var activeIds = memberships.Where(m => !ProjectWorkspaceService.IsReadOnly(m.Project)).Select(m => m.Id).ToArray();
        var workspace = new ProjectWorkspaceService(db);
        if (!await workspace.ReleaseOpenAssignmentsAsync(activeIds, now, ct))
            return new(GroupStatus.Conflict, "Reassign open tasks that have no other assignee before changing group membership.");

        foreach (var membership in memberships)
        {
            if (successors.TryGetValue(membership.ProjectId, out var successor))
            {
                successor.IsLeader = true;
                AddActivity(membership, "LeadershipTransferred", "Project leadership passed to the group leader.", now);
            }
            membership.RemovedAt = now;
            membership.IsLeader = false;
            AddActivity(membership, "MemberRemoved", voluntary
                ? "Left the project by leaving the group." : "Lost project access after removal from the group.", now);
        }
        member.RemovedAt = now;
        member.IsManager = false;
        await RevokeGroupInvitationsAsync(member.GroupId, member.UserId, ct);
        return new(GroupStatus.Success, voluntary ? "You left the group and all its projects."
            : "Member removed from the group and all its projects.", member.GroupId);
    }

    public Task<GroupOperationResult> SetArchivedAsync(
        int id, bool archived, string userId, CancellationToken ct = default) =>
        ManagerOperationAsync(id, userId, async (group, _) =>
        {
            if (archived && await HasActiveProjectsAsync(id, ct))
            {
                return new(GroupStatus.ActiveProjects,
                    "This group still has active projects. Ask their project leaders to complete or archive them first.", id);
            }
            group.ArchivedAt = archived ? DateTimeOffset.UtcNow : null;
            if (archived)
            {
                await ClearGroupInvitationsAsync(id, ct);
                var invites = await db.ProjectInvitations.Where(invitation => invitation.Project.ProjectGroupId == id
                    && invitation.IncludeGroupMembership && invitation.AcceptedAt == null && invitation.RevokedAt == null)
                    .ToListAsync(ct);
                foreach (var invitation in invites)
                {
                    invitation.RevokedAt = DateTimeOffset.UtcNow;
                }
            }

            return new(GroupStatus.Success, archived
                ? "Group archived. All of its projects are already closed; their records remain available to their participants."
                : "Group restored. Previously revoked invitations remain revoked.", id);
        }, ct);

    private async Task<GroupOperationResult> ManagerOperationAsync(
        int id, string userId, Func<ProjectGroup, GroupChoice, Task<GroupOperationResult>> operation, CancellationToken ct) =>
        await ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await GroupLocks.LockAsync(db, id, ct);
            var group = await VisibleGroups(userId).SingleOrDefaultAsync(item => item.Id == id, ct);
            if (group is null)
            {
                return new(GroupStatus.NotFound, "This group is not available to your account.");
            }

            var choice = await BuildChoiceAsync(group, userId, ct);
            if (!choice.IsManager || await LockLiveUserAsync(userId, ct) is null)
            {
                return new(GroupStatus.Forbidden, "Only the current group manager can do that.");
            }

            var result = await operation(group, choice);
            if (result.Succeeded)
            {
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }

            return result;
        });

    private Task<bool> HasActiveProjectsAsync(int groupId, CancellationToken ct) =>
        db.Projects.AnyAsync(project => project.ProjectGroupId == groupId
            && project.CompletedAt == null && project.ArchivedAt == null, ct);

    private IQueryable<ProjectGroup> VisibleGroups(string userId) => db.ProjectGroups.Where(group =>
        db.GroupMembers.Any(member => member.GroupId == group.Id && member.UserId == userId
            && member.RemovedAt == null && member.User.NormalizedUserName != null));

    private async Task<GroupChoice> BuildChoiceAsync(ProjectGroup group, string userId, CancellationToken ct)
    {
        var groupRows = await db.GroupMembers.AsNoTracking().Include(member => member.User)
            .Where(member => member.GroupId == group.Id).ToListAsync(ct);
        var members = groupRows.Where(member => member.RemovedAt is null && member.User.NormalizedUserName is not null)
            .Select(member => new GroupMemberDisplay(member.UserId, member.User.FullName, member.IsManager, member.JoinedAt))
            .ToDictionary(member => member.UserId, StringComparer.Ordinal);
        var creator = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == group.CreatedById, ct);

        // The migration stores the legacy candidates once. Never infer future
        // group membership from later project-only invitations or project roles.
        var roster = members.Values.OrderByDescending(member => member.IsManager)
            .ThenBy(member => member.Name, StringComparer.OrdinalIgnoreCase).ThenBy(member => member.UserId, StringComparer.Ordinal).ToList();
        var isManager = roster.Any(member => member.UserId == userId && member.IsManager);
        return new(group.Id, group.Name, creator?.FullName ?? "Deleted member", group.CreatedById == userId,
            isManager, group.ArchivedAt.HasValue, !group.RosterConfirmed, group.HasLegacyNameConflict, roster)
        {
            HasActiveProjects = isManager && await HasActiveProjectsAsync(group.Id, ct)
        };
    }

    private async Task<ApplicationUser?> LockLiveUserAsync(string userId, CancellationToken ct)
    {
        var user = await db.Users.FromSqlInterpolated($"""
            SELECT * FROM [AspNetUsers] WITH (HOLDLOCK) WHERE [Id] = {userId}
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        return user?.NormalizedUserName is not null ? user : null;
    }

    private async Task RevokeGroupInvitationsAsync(int groupId, string userId, CancellationToken ct)
    {
        await ClearGroupInvitationsAsync(groupId, ct, userId);
        var email = await db.Users.Where(user => user.Id == userId).Select(user => user.NormalizedEmail).SingleOrDefaultAsync(ct);
        var invitations = await db.ProjectInvitations.Where(invitation => invitation.Project.ProjectGroupId == groupId
            && invitation.IncludeGroupMembership && invitation.AcceptedAt == null && invitation.RevokedAt == null
            && (invitation.InvitedBy.UserId == userId
                || (email != null && invitation.RecipientEmail != null && invitation.RecipientEmail.Trim().ToUpper() == email)))
            .ToListAsync(ct);
        foreach (var invitation in invitations)
        {
            invitation.RevokedAt = DateTimeOffset.UtcNow;
        }
    }

    private void AddActivity(ProjectMember actor, string kind, string description, DateTimeOffset now) =>
        db.ProjectActivities.Add(new ProjectActivity
        {
            Project = actor.Project, Actor = actor, EventType = kind, Description = description, OccurredAt = now
        });

    private async Task<GroupOperationResult> ExecuteAsync(Func<Task<GroupOperationResult>> operation)
    {
        try
        {
            return await operation();
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return new(GroupStatus.Conflict, "The group changed or its name is already in use. Refresh and try again.");
        }
        catch (SqlException exception) when (exception.Number is 1205 or 1222 or 2601 or 2627 or 51001 or -2)
        {
            db.ChangeTracker.Clear();
            return new(GroupStatus.Conflict, "The group is being updated. Refresh and try again.");
        }
    }
}

using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;

namespace TeamTrack.Services;

public sealed class ProjectTaskService(ApplicationDbContext db, ProjectWorkspaceService workspaces)
{
    public static readonly TimeSpan DeadlineOffset = TimeSpan.FromHours(8);

    internal static async Task<bool> IsReadOnlyAsync(ApplicationDbContext db, Project project, CancellationToken ct) =>
        ProjectWorkspaceService.IsReadOnly(project) ||
        await db.PeerEvaluations.AnyAsync(e => e.ProjectId == project.Id && e.ClosedAt != null, ct);

    public async Task<(TaskResult Result, string[] Emails)> SaveAsync(
        int projectId, int? taskId, string userId, EditTaskInput input, CancellationToken ct)
    {
        await using var transaction = await workspaces.LockProjectAsync(projectId, ct);
        var actor = await FindActorAsync(projectId, userId, ct);
        if (actor?.IsLeader != true)
        {
            return (TaskResult.NotFound, []);
        }

        if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
        {
            return (TaskResult.ReadOnly, []);
        }

        var assigneeIds = input.AssigneeIds.Distinct().ToArray();
        var members = await db.ProjectMembers.Include(member => member.User)
            .Where(member => member.ProjectId == projectId && member.RemovedAt == null
                && assigneeIds.Contains(member.Id))
            .ToListAsync(ct);
        if (members.Count == 0 || members.Count != assigneeIds.Length)
        {
            return (TaskResult.InvalidAssignees, []);
        }

        var now = DateTimeOffset.UtcNow;
        var deadline = new DateTimeOffset(DateTime.SpecifyKind(input.Deadline!.Value, DateTimeKind.Unspecified),
            DeadlineOffset);
        if (taskId is null && deadline <= now)
        {
            return (TaskResult.PastDeadline, []);
        }

        var title = input.Title.Trim();
        ProjectTask task;
        List<TaskAssignment> assignments = [];
        if (taskId is int existingId)
        {
            var existing = await db.ProjectTasks.SingleOrDefaultAsync(
                item => item.ProjectId == projectId && item.Id == existingId, ct);
            if (existing is null)
            {
                return (TaskResult.NotFound, []);
            }

            if (existing.Status is ProjectTaskStatus.ForReview or ProjectTaskStatus.Done)
            {
                return (TaskResult.InvalidStatus, []);
            }

            task = existing;
            assignments = await db.TaskAssignments
                .Where(item => item.ProjectId == projectId && item.ProjectTaskId == existingId)
                .ToListAsync(ct);
            if (task.Deadline != deadline)
            {
                workspaces.Log(actor, "TaskDeadlineChanged", $"Changed the deadline for “{title}” from {task.Deadline:u} to {deadline:u}.", now);
            }
        }
        else
        {
            task = new ProjectTask { ProjectId = projectId, Title = title };
            db.ProjectTasks.Add(task);
        }

        task.Title = title;
        task.Description = input.Description?.Trim();
        task.Priority = input.Priority?.Trim();
        task.Deadline = deadline;

        foreach (var assignment in assignments.Where(item =>
            item.UnassignedAt is null && !assigneeIds.Contains(item.ProjectMemberId)))
        {
            assignment.UnassignedAt = now;
        }

        var emails = new List<string>();
        foreach (var member in members)
        {
            var assignment = assignments.SingleOrDefault(item => item.ProjectMemberId == member.Id);
            if (assignment is null)
            {
                db.TaskAssignments.Add(new TaskAssignment
                {
                    ProjectId = projectId,
                    Task = task,
                    Member = member,
                    AssignedAt = now
                });
            }
            else if (assignment.UnassignedAt.HasValue)
            {
                assignment.UnassignedAt = null;
                assignment.AssignedAt = now;
            }
            else
            {
                continue;
            }

            if (member.User.Email is { } email)
            {
                emails.Add(email);
            }
        }

        workspaces.Log(actor, taskId is null ? "TaskCreated" : "TaskEdited",
            $"{(taskId is null ? "Created" : "Edited")} task “{title}”.", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (TaskResult.Success, emails.ToArray());
    }

    public async Task<TaskResult> UpdateStatusAsync(
        int projectId, int taskId, string userId, ProjectTaskStatus status, CancellationToken ct)
    {
        await using var transaction = await workspaces.LockProjectAsync(projectId, ct);
        var actor = await FindActorAsync(projectId, userId, ct);
        if (actor is null || !await db.TaskAssignments.AnyAsync(item =>
            item.ProjectId == projectId && item.ProjectTaskId == taskId
            && item.ProjectMemberId == actor.Id && item.UnassignedAt == null, ct))
        {
            return TaskResult.NotFound;
        }

        var task = await db.ProjectTasks.SingleAsync(item => item.ProjectId == projectId && item.Id == taskId, ct);
        if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
        {
            return TaskResult.ReadOnly;
        }

        var hasSubmittedWork = status == ProjectTaskStatus.NotStarted
            && await db.Deliverables.AnyAsync(item => item.ProjectId == projectId && item.ProjectTaskId == taskId, ct);
        if (!TaskWorkflowRules.CanChangeStatus(task.Status, status, hasSubmittedWork))
        {
            return TaskResult.InvalidStatus;
        }

        if (task.Status == status)
        {
            return TaskResult.Success;
        }

        workspaces.Log(actor, "TaskStatusChanged", $"Changed “{task.Title}” from {task.Status} to {status}.",
            DateTimeOffset.UtcNow);
        task.Status = status;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TaskResult.Success;
    }

    public async Task<TaskResult> ReviewAsync(int projectId, int taskId, string userId, bool approve,
        CancellationToken ct, string? revisionNotes = null)
    {
        await using var transaction = await workspaces.LockProjectAsync(projectId, ct);
        var actor = await FindActorAsync(projectId, userId, ct);
        if (actor?.IsLeader != true)
        {
            return TaskResult.NotFound;
        }

        var task = await db.ProjectTasks.SingleOrDefaultAsync(item => item.ProjectId == projectId && item.Id == taskId, ct);
        if (task is null)
        {
            return TaskResult.NotFound;
        }

        if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
        {
            return TaskResult.ReadOnly;
        }

        if (task.Status != ProjectTaskStatus.ForReview)
        {
            return TaskResult.InvalidStatus;
        }

        if (!approve && !TaskWorkflowRules.AreRevisionNotesValid(revisionNotes))
        {
            return TaskResult.InvalidRevisionNotes;
        }

        var now = DateTimeOffset.UtcNow;
        task.Status = approve ? ProjectTaskStatus.Done : ProjectTaskStatus.InProgress;
        if (approve)
        {
            task.ApprovedAt = now;
            task.ApprovedBy = actor;
            var assignments = await db.TaskAssignments.Where(item =>
                item.ProjectId == projectId && item.ProjectTaskId == taskId
                && item.UnassignedAt == null && item.Member.RemovedAt == null).ToListAsync(ct);
            foreach (var assignment in assignments)
            {
                assignment.CompletedAt = now;
            }
        }
        else
        {
            task.RevisionNotes = TaskWorkflowRules.NormalizeRevisionNotes(revisionNotes);
            task.ReturnedForRevisionAt = now;
        }

        workspaces.Log(actor, approve ? "TaskApproved" : "TaskReturned",
            approve ? $"Approved “{task.Title}” as done."
                : $"Returned “{task.Title}” to in progress."
                    + (task.RevisionNotes is null ? string.Empty : $" Revision notes: {task.RevisionNotes}"), now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TaskResult.Success;
    }

    public async Task<TaskResult> DeleteAsync(
        int projectId, int taskId, string userId,
        CancellationToken ct)
    {
        await using var transaction =
            await workspaces.LockProjectAsync(projectId, ct);

        var actor = await FindActorAsync(projectId, userId, ct);

        if (actor?.IsLeader != true)
        {
            return TaskResult.NotFound;
        }

        // Only the current group leader can delete tasks.
        var isGroupLeader = await db.GroupMembers.AnyAsync(
            member => member.GroupId == actor.Project.ProjectGroupId
                && member.UserId == userId
                && member.IsManager
                && member.RemovedAt == null, ct);

        if (!isGroupLeader)
        {
            return TaskResult.NotFound;
        }

        if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
        {
            return TaskResult.ReadOnly;
        }

        var task = await db.ProjectTasks.SingleOrDefaultAsync(
            item => item.ProjectId == projectId
                && item.Id == taskId, ct);

        if (task is null)
        {
            return TaskResult.NotFound;
        }

        if (task.Status is ProjectTaskStatus.ForReview
            or ProjectTaskStatus.Done)
        {
            return TaskResult.InvalidStatus;
        }

        // Protect existing submitted contributions.
        var hasDeliverables = await db.Deliverables.AnyAsync(
            item => item.ProjectId == projectId
                && item.ProjectTaskId == taskId, ct);

        if (hasDeliverables)
        {
            return TaskResult.HasDeliverables;
        }

        var assignments = await db.TaskAssignments
            .Where(item => item.ProjectId == projectId
                && item.ProjectTaskId == taskId)
            .ToListAsync(ct);

        db.TaskAssignments.RemoveRange(assignments);
        db.ProjectTasks.Remove(task);

        workspaces.Log(actor, "TaskDeleted",
            $"Deleted task “{task.Title}”.",
            DateTimeOffset.UtcNow);

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return TaskResult.Success;
    }

    private Task<ProjectMember?> FindActorAsync(int projectId, string userId, CancellationToken ct) =>
        db.ProjectMembers.Include(item => item.Project)
            .SingleOrDefaultAsync(item => item.ProjectId == projectId && item.UserId == userId
                && item.RemovedAt == null, ct);
}

public enum TaskResult
{
    Success,
    NotFound,
    ReadOnly,
    InvalidStatus,
    InvalidAssignees,
    InvalidRevisionNotes,
    PastDeadline,
    HasDeliverables
}

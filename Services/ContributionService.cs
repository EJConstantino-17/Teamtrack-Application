using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;

namespace TeamTrack.Services;

public sealed class ContributionService(
    ApplicationDbContext db,
    ProjectWorkspaceService workspaces,
    IWebHostEnvironment environment,
    ILogger<ContributionService> logger)
{
    private string StorageDirectory => Path.Combine(environment.ContentRootPath, "App_Data", "deliverables");

    public async Task<SubmissionResult> SubmitAsync(
        int projectId, string userId, SubmitDeliverableInput input, CancellationToken ct)
    {
        await using var transaction = await workspaces.LockProjectAsync(projectId, ct);
        var actor = await db.ProjectMembers.Include(member => member.Project)
            .SingleOrDefaultAsync(member => member.ProjectId == projectId && member.UserId == userId
                && member.RemovedAt == null, ct);
        if (actor is null)
        {
            return SubmissionResult.NotFound;
        }

        if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
        {
            return SubmissionResult.ReadOnly;
        }

        // New submissions must belong to an assigned task. Existing nullable task IDs
        // in historical deliverables are deliberately left unchanged.
        if (input.TaskId is not int taskId)
        {
            return SubmissionResult.InvalidTask;
        }

        var task = await db.TaskAssignments.Where(assignment => assignment.ProjectId == projectId
                && assignment.ProjectTaskId == taskId && assignment.ProjectMemberId == actor.Id
                && assignment.UnassignedAt == null && assignment.Task.ProjectId == projectId)
            .Select(assignment => assignment.Task).SingleOrDefaultAsync(ct);
        if (task is null)
        {
            return SubmissionResult.InvalidTask;
        }

        // This check runs under the same project lock as status changes/reviews.
        // A task being reviewed cannot receive a different submission mid-review.
        if (!TaskDeliverableRules.CanSubmit(task.Status))
        {
            return SubmissionResult.TaskLocked;
        }

        if (TaskDeliverableRules.ValidateInput(input).Count != 0)
        {
            return SubmissionResult.InvalidInput;
        }

        var now = DateTimeOffset.UtcNow;
        var deliverable = new Deliverable
        {
            ProjectId = projectId,
            ProjectTaskId = task.Id,
            SubmittedByMemberId = actor.Id,
            SubmittedAt = now,
            DeadlineAtSubmission = task.Deadline,
            LinkUrl = input.File is null ? input.LinkUrl?.Trim() : null,
            Notes = input.Notes?.Trim()
        };
        string? filePath = null;
        var commitStarted = false;
        try
        {
            if (input.File is { } upload)
            {
                deliverable.StorageKey = Guid.NewGuid().ToString("N");
                deliverable.OriginalFileName = SafeDownloadName(upload.FileName);
                Directory.CreateDirectory(StorageDirectory);
                var path = Path.Combine(StorageDirectory, deliverable.StorageKey);
                await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, bufferSize: 81920, useAsync: true);
                filePath = path;
                await upload.CopyToAsync(destination, ct);
            }

            db.Deliverables.Add(deliverable);
            // Persist the first work record and its status transition together.
            // Failed validation, file storage or database commits must not start the task.
            if (task.Status == ProjectTaskStatus.NotStarted)
            {
                task.Status = ProjectTaskStatus.InProgress;
                workspaces.Log(actor, "TaskStatusChanged",
                    $"Started “{task.Title}” by submitting a deliverable.", now);
            }
            workspaces.Log(actor, "DeliverableSubmitted", $"Submitted a deliverable for task “{task.Title}”.", now);
            await db.SaveChangesAsync(ct);
            // An ambiguous commit must not remove a file that a persisted row might reference.
            commitStarted = true;
            await transaction.CommitAsync(CancellationToken.None);
            return SubmissionResult.Success;
        }
        catch
        {
            if (!commitStarted && filePath is not null)
            {
                try
                {
                    System.IO.File.Delete(filePath);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(error, "Could not clean up an uncommitted deliverable file.");
                }
            }

            throw;
        }
    }

    public FileStream? OpenFile(string? storageKey)
    {
        if (!Guid.TryParseExact(storageKey, "N", out var key))
        {
            return null;
        }

        try
        {
            return new FileStream(Path.Combine(StorageDirectory, key.ToString("N")), FileMode.Open,
                FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string SafeDownloadName(string name)
    {
        var fileName = name.Replace('\\', '/').Split('/')[^1];
        var cleanName = string.Concat(fileName.Where(character => !char.IsControl(character))).Trim();
        return cleanName.Length switch
        {
            0 => "deliverable",
            > 255 => cleanName[..255],
            _ => cleanName
        };
    }
}

public enum SubmissionResult
{
    Success,
    NotFound,
    ReadOnly,
    InvalidTask,
    TaskLocked,
    InvalidInput
}

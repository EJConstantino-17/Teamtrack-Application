using System.Net.Mail;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class TasksController(
    ApplicationDbContext db,
    UserManager<ApplicationUser> users,
    ProjectTaskService tasks,
    IEmailSender emailSender,
    ILogger<TasksController> logger,
    ContributionService contributions) : Controller
{
    private string UserId => users.GetUserId(User)!;

    public async Task<IActionResult> Index(int projectId, CancellationToken ct, int? openTask = null)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        return View(await BuildWorkspaceAsync(actor, openTask, null, ct));
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int projectId, int? id, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor?.IsLeader != true)
        {
            return NotFound();
        }

        if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
        {
            return Respond(projectId, TaskResult.ReadOnly, string.Empty);
        }

        var input = new EditTaskInput();
        if (id is int taskId)
        {
            var task = await db.ProjectTasks.AsNoTracking()
                .SingleOrDefaultAsync(item => item.ProjectId == projectId && item.Id == taskId, ct);
            if (task is null)
            {
                return NotFound();
            }

            if (task.Status is ProjectTaskStatus.ForReview or ProjectTaskStatus.Done)
            {
                return Respond(projectId, TaskResult.InvalidStatus, string.Empty);
            }

            input = new EditTaskInput
            {
                Title = task.Title,
                Description = task.Description,
                Priority = task.Priority,
                Deadline = task.Deadline.ToOffset(ProjectTaskService.DeadlineOffset).DateTime,
                AssigneeIds = await db.TaskAssignments.Where(assignment => assignment.ProjectId == projectId
                    && assignment.ProjectTaskId == taskId && assignment.UnassignedAt == null
                    && assignment.Member.RemovedAt == null)
                    .Select(assignment => assignment.ProjectMemberId).ToArrayAsync(ct)
            };
        }

        await LoadFormAsync(actor, id, ct);
        return View(input);
    }

    [HttpPost]
    public async Task<IActionResult> Edit(int projectId, int? id, EditTaskInput input, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor?.IsLeader != true)
        {
            return NotFound();
        }

        if (input.Deadline is DateTime deadline && deadline.Ticks < ProjectTaskService.DeadlineOffset.Ticks)
        {
            ModelState.AddModelError(nameof(input.Deadline), "Enter a valid deadline.");
        }

        if (!ModelState.IsValid)
        {
            await LoadFormAsync(actor, id, ct);
            return View(input);
        }

        var (result, emails) = await tasks.SaveAsync(projectId, id, UserId, input, ct);
        if (result == TaskResult.PastDeadline)
        {
            ModelState.AddModelError(nameof(input.Deadline), "Choose a future date and time in Philippine time.");
        }
        else if (result == TaskResult.InvalidAssignees)
        {
            ModelState.AddModelError(nameof(input.AssigneeIds), "Select active members of this project.");
        }

        if (!ModelState.IsValid)
        {
            await LoadFormAsync(actor, id, ct);
            return View(input);
        }

        if (result != TaskResult.Success)
        {
            return Respond(projectId, result, string.Empty);
        }

        var delivered = await SendAssignmentNoticesAsync(input, emails);
        return Respond(projectId, result, delivered
            ? "Task saved."
            : "Task saved. Some assignment emails could not be sent.");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(
        int projectId, int id, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        var result = await tasks.DeleteAsync(
            projectId, id, UserId, ct);

        return Respond(projectId, result, "Task deleted successfully.");
    }
    [HttpPost]
    public async Task<IActionResult> Status(int projectId, int id, [FromForm] ProjectTaskStatus? status,
        CancellationToken ct, [FromForm] bool confirmed = false)
    {
        if (!ModelState.IsValid || status is null)
        {
            return BadRequest();
        }

        if (status == ProjectTaskStatus.ForReview && !confirmed)
        {
            var actor = await FindMembershipAsync(projectId, ct);
            if (actor is null)
            {
                return NotFound();
            }
            if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
            {
                return Respond(projectId, TaskResult.ReadOnly, string.Empty, id);
            }

            var task = await db.TaskAssignments.AsNoTracking()
                .Where(assignment => assignment.ProjectId == projectId && assignment.ProjectTaskId == id
                    && assignment.ProjectMemberId == actor.Id && assignment.UnassignedAt == null
                    && assignment.Task.ProjectId == projectId)
                .Select(assignment => assignment.Task).SingleOrDefaultAsync(ct);
            if (task is null)
            {
                return NotFound();
            }
            if (!TaskWorkflowRules.CanChangeStatus(task.Status, status.Value, hasSubmittedWork: false))
            {
                return Respond(projectId, TaskResult.InvalidStatus, string.Empty, id);
            }

            // This fallback also requires confirmation when JavaScript is unavailable.
            // The confirmed POST rechecks authorization/status under the service lock.
            return View("ConfirmWorkflow", new TaskWorkflowConfirmation(projectId, id, task.Title, false, null));
        }

        var result = await tasks.UpdateStatusAsync(projectId, id, UserId, status.Value, ct);
        if (result == TaskResult.InvalidStatus && status == ProjectTaskStatus.NotStarted)
        {
            TempData["TaskNotice"] = "Not started is unavailable once work has been submitted, or while the task is under review or done.";
            return RedirectToTask(projectId, id);
        }
        return Respond(projectId, result, status == ProjectTaskStatus.ForReview
            ? "Task sent for review. Further submissions are paused until the leader returns it for revision."
            : "Task status updated.", id);
    }

    [HttpPost]
    public async Task<IActionResult> Review(int projectId, int id, [FromForm] bool? approve,
        CancellationToken ct, [FromForm] string? revisionNotes = null, [FromForm] bool confirmed = false)
    {
        if (!ModelState.IsValid || approve is null)
        {
            return BadRequest();
        }

        if (approve.Value)
        {
            return Respond(projectId, await tasks.ReviewAsync(projectId, id, UserId, true, ct),
                "Task approved.", id);
        }

        var actor = await FindMembershipAsync(projectId, ct);
        if (actor?.IsLeader != true)
        {
            return NotFound();
        }
        if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
        {
            return Respond(projectId, TaskResult.ReadOnly, string.Empty, id);
        }
        var task = await db.ProjectTasks.AsNoTracking()
            .SingleOrDefaultAsync(item => item.ProjectId == projectId && item.Id == id, ct);
        if (task is null)
        {
            return NotFound();
        }
        if (task.Status != ProjectTaskStatus.ForReview)
        {
            return Respond(projectId, TaskResult.InvalidStatus, string.Empty, id);
        }

        if (!TaskWorkflowRules.AreRevisionNotesValid(revisionNotes))
        {
            ModelState.AddModelError(nameof(TaskWorkflowConfirmation.RevisionNotes),
                "Revision notes must be 1,000 characters or fewer.");
        }
        if (!confirmed || !ModelState.IsValid)
        {
            return View("ConfirmWorkflow", new TaskWorkflowConfirmation(projectId, id, task.Title, true, revisionNotes));
        }

        var result = await tasks.ReviewAsync(projectId, id, UserId, false, ct, revisionNotes);
        if (result == TaskResult.InvalidRevisionNotes)
        {
            ModelState.AddModelError(nameof(TaskWorkflowConfirmation.RevisionNotes),
                "Revision notes must be 1,000 characters or fewer.");
            return View("ConfirmWorkflow", new TaskWorkflowConfirmation(projectId, id, task.Title, true, revisionNotes));
        }
        return Respond(projectId, result, "Task returned to in progress. The revision request is available inside the task.", id);
    }

    [HttpPost]
    [RequestSizeLimit(SubmitDeliverableInput.MaxFileBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = SubmitDeliverableInput.MaxFileBytes + 64 * 1024)]
    public async Task<IActionResult> SubmitDeliverable(int projectId, int id,
        [Bind(Prefix = "Deliverable")] SubmitDeliverableInput input, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        if (await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct))
        {
            return Respond(projectId, TaskResult.ReadOnly, string.Empty, id);
        }

        var task = await db.TaskAssignments.AsNoTracking()
            .Where(assignment => assignment.ProjectId == projectId && assignment.ProjectTaskId == id
                && assignment.ProjectMemberId == actor.Id && assignment.UnassignedAt == null
                && assignment.Task.ProjectId == projectId)
            .Select(assignment => assignment.Task).SingleOrDefaultAsync(ct);
        if (task is null)
        {
            return NotFound();
        }

        if (!TaskDeliverableRules.CanSubmit(task.Status))
        {
            return Respond(projectId, TaskResult.InvalidStatus, string.Empty, id);
        }

        // The task in this route is authoritative. A posted TaskId cannot move the
        // submission to another task or project, even if the HTML is tampered with.
        input.TaskId = id;
        ModelState.Remove("Deliverable.TaskId");
        if (ModelState.IsValid)
        {
            foreach (var error in TaskDeliverableRules.ValidateInput(input))
            {
                var names = error.MemberNames.DefaultIfEmpty(string.Empty);
                foreach (var name in names)
                {
                    ModelState.AddModelError(string.IsNullOrEmpty(name) ? "Deliverable" : $"Deliverable.{name}",
                        error.ErrorMessage ?? "Check the deliverable details.");
                }
            }
        }

        if (ModelState.IsValid)
        {
            try
            {
                var result = await contributions.SubmitAsync(projectId, UserId, input, ct);
                switch (result)
                {
                    case SubmissionResult.Success:
                        return Respond(projectId, TaskResult.Success,
                            "Deliverable submitted. The task is now in progress. When all assignees are ready, send it for review.", id);
                    case SubmissionResult.NotFound:
                        return NotFound();
                    case SubmissionResult.ReadOnly:
                        return Respond(projectId, TaskResult.ReadOnly, string.Empty, id);
                    case SubmissionResult.InvalidTask:
                        TempData["TaskNotice"] = "Your assignment has changed. You can submit only to a task currently assigned to you.";
                        return RedirectToTask(projectId, id);
                    case SubmissionResult.TaskLocked:
                        return Respond(projectId, TaskResult.InvalidStatus, string.Empty, id);
                    case SubmissionResult.InvalidInput:
                        ModelState.AddModelError("Deliverable", "Provide one valid file or HTTP/HTTPS link and check the notes.");
                        break;
                    default:
                        throw new InvalidOperationException("Unknown deliverable submission result.");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogError(error, "Could not store a deliverable for project {ProjectId}, task {TaskId}.", projectId, id);
                ModelState.AddModelError("Deliverable", "The file could not be stored. Select it again and retry.");
            }
        }

        // Browsers do not repopulate a file input. Retain link/notes and show the
        // errors only inside the task that was submitted.
        input.File = null;
        return View("Index", await BuildWorkspaceAsync(actor, id, input, ct));
    }

    private async Task<TaskWorkspace> BuildWorkspaceAsync(ProjectMember actor, int? openTask,
        SubmitDeliverableInput? deliverableInput, CancellationToken ct)
    {
        var projectId = actor.ProjectId;
        var items = await db.ProjectTasks.AsNoTracking().Where(task => task.ProjectId == projectId)
            .OrderBy(task => task.Deadline).ThenBy(task => task.Id)
            .Select(task => new
            {
                Task = task,
                HasSubmittedWork = db.Deliverables.Any(deliverable =>
                    deliverable.ProjectId == projectId && deliverable.ProjectTaskId == task.Id),
                Assignments = db.TaskAssignments
                    .Where(assignment => assignment.ProjectId == projectId && assignment.ProjectTaskId == task.Id
                        && assignment.UnassignedAt == null
                        && (assignment.Member.RemovedAt == null || task.Status == ProjectTaskStatus.Done))
                    .OrderBy(assignment => assignment.Member.User.FullName)
                    .Select(assignment => new { assignment.ProjectMemberId, assignment.Member.User.FullName })
                    .ToList()
            }).ToListAsync(ct);

        // Match Contributions' existing privacy rule for both files and link/notes:
        // leaders see their project's records; members see their own submissions.
        var submissions = await db.Deliverables.AsNoTracking()
            .Where(item => item.ProjectId == projectId && item.ProjectTaskId != null
                && (actor.IsLeader || item.SubmittedByMemberId == actor.Id))
            .OrderByDescending(item => item.SubmittedAt).ThenByDescending(item => item.Id)
            .Select(item => new
            {
                TaskId = item.ProjectTaskId!.Value,
                item.Id,
                SubmittedByName = item.SubmittedBy.User.FullName,
                IsMine = item.SubmittedByMemberId == actor.Id,
                item.OriginalFileName,
                item.LinkUrl,
                item.Notes,
                item.SubmittedAt,
                item.DeadlineAtSubmission
            }).ToListAsync(ct);
        var byTask = submissions.ToLookup(item => item.TaskId, item => new TaskDeliverableItem(
            item.Id, item.SubmittedByName, item.IsMine, item.OriginalFileName, item.LinkUrl, item.Notes,
            item.SubmittedAt.ToOffset(ProjectTaskService.DeadlineOffset),
            item.DeadlineAtSubmission?.ToOffset(ProjectTaskService.DeadlineOffset)));
        var rows = items.Select(item => new TaskListItem(item.Task.Id, item.Task.Title, item.Task.Description,
            item.Task.Priority, item.Task.Deadline.ToOffset(ProjectTaskService.DeadlineOffset), item.Task.Status,
            item.Assignments.Select(assignment => assignment.FullName).ToArray(),
            item.Assignments.Any(assignment => assignment.ProjectMemberId == actor.Id))
        {
            Deliverables = byTask[item.Task.Id].ToArray(),
            HasSubmittedWork = item.HasSubmittedWork,
            RevisionNotes = item.Task.RevisionNotes,
            ReturnedForRevisionAt = item.Task.ReturnedForRevisionAt?.ToOffset(ProjectTaskService.DeadlineOffset)
        }).ToArray();

        var readOnly = await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct);
        if (actor.IsLeader && !readOnly)
        {
            await LoadFormAsync(actor, null, ct);
        }

        return new TaskWorkspace(projectId, actor.Project.Title, actor.IsLeader,
            readOnly, DateTimeOffset.UtcNow, rows)
        {
            ExpandedTaskId = rows.Any(task => task.Id == openTask) ? openTask : null,
            DeliverableInput = deliverableInput
        };
    }

    private Task<ProjectMember?> FindMembershipAsync(int id, CancellationToken ct) =>
        db.ProjectMembers.AsNoTracking().Include(item => item.Project)
            .SingleOrDefaultAsync(item => item.ProjectId == id && item.UserId == UserId && item.RemovedAt == null, ct);

    private async Task LoadFormAsync(ProjectMember actor, int? id, CancellationToken ct)
    {
        var members = await db.ProjectMembers.AsNoTracking()
            .Where(item => item.ProjectId == actor.ProjectId && item.RemovedAt == null)
            .OrderBy(item => item.User.FullName)
            .Select(item => new { item.Id, item.User.FullName }).ToListAsync(ct);
        ViewData["Assignees"] = new MultiSelectList(members, "Id", "FullName");
        ViewData["ProjectId"] = actor.ProjectId;
        ViewData["TaskId"] = id;
        ViewData["CanDeleteTask"] = id.HasValue
            && !await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct)
            && await db.GroupMembers.AnyAsync(member =>
                member.GroupId == actor.Project.ProjectGroupId
                && member.UserId == actor.UserId
                && member.IsManager
                && member.RemovedAt == null, ct);
    }

    private async Task<bool> SendAssignmentNoticesAsync(EditTaskInput input, string[] emails)
    {
        var delivered = true;
        foreach (var email in emails)
        {
            try
            {
                await emailSender.SendEmailAsync(email, "New TeamTrack task assignment",
                    $"<p>You have been assigned “{HtmlEncoder.Default.Encode(input.Title.Trim())}”.</p>"
                    + $"<p>Deadline: {input.Deadline:yyyy-MM-dd HH:mm} Philippine time (UTC+08:00).</p>"
                    + "<p>Open My Tracks in TeamTrack to view the task.</p>");
            }
            catch (Exception exception) when (exception is SmtpException or IOException
                or UnauthorizedAccessException or InvalidOperationException or FormatException)
            {
                delivered = false;
                logger.LogError("Task assignment email delivery failed ({ErrorType}).", exception.GetType().Name);
            }
        }

        return delivered;
    }

    private IActionResult Respond(int projectId, TaskResult result, string message, int? openTask = null)
    {
        if (result == TaskResult.NotFound)
        {
            return NotFound();
        }

        TempData["TaskNotice"] = result switch
        {
            TaskResult.Success => message,
            TaskResult.ReadOnly => "Tasks and deliverables are read-only.",
            _ => "This action is unavailable for the task's current status."
        };
        return RedirectToTask(projectId, openTask);
    }

    private IActionResult RedirectToTask(int projectId, int? openTask) =>
        RedirectToAction(nameof(Index), "Tasks", new { projectId, openTask },
            openTask is int taskId ? $"task-{taskId}" : null);
}


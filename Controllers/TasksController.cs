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
public class TasksController(
    ApplicationDbContext db,
    UserManager<ApplicationUser> users,
    ProjectTaskService tasks,
    IEmailSender emailSender,
    ILogger<TasksController> logger) : Controller
{
    private string UserId => users.GetUserId(User)!;

    public async Task<IActionResult> Index(int projectId, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        var items = await db.ProjectTasks.AsNoTracking().Where(task => task.ProjectId == projectId)
            .OrderBy(task => task.Deadline).ThenBy(task => task.Id)
            .Select(task => new
            {
                Task = task,
                Assignments = db.TaskAssignments
                    .Where(assignment => assignment.ProjectId == projectId && assignment.ProjectTaskId == task.Id
                        && assignment.UnassignedAt == null
                        && (assignment.Member.RemovedAt == null || task.Status == ProjectTaskStatus.Done))
                    .OrderBy(assignment => assignment.Member.User.FullName)
                    .Select(assignment => new { assignment.ProjectMemberId, assignment.Member.User.FullName })
                    .ToList()
            }).ToListAsync(ct);
        var rows = items.Select(item => new TaskListItem(item.Task.Id, item.Task.Title, item.Task.Description,
            item.Task.Priority, item.Task.Deadline.ToOffset(ProjectTaskService.DeadlineOffset), item.Task.Status,
            item.Assignments.Select(assignment => assignment.FullName).ToArray(),
            item.Assignments.Any(assignment => assignment.ProjectMemberId == actor.Id))).ToArray();

        if (actor.IsLeader && !ProjectWorkspaceService.IsReadOnly(actor.Project))
        {
            await LoadFormAsync(actor, null, ct);
        }

        return View(new TaskWorkspace(projectId, actor.Project.Title, actor.IsLeader,
            ProjectWorkspaceService.IsReadOnly(actor.Project), DateTimeOffset.UtcNow, rows));
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int projectId, int? id, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor?.IsLeader != true)
        {
            return NotFound();
        }

        if (ProjectWorkspaceService.IsReadOnly(actor.Project))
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
        if (result == TaskResult.InvalidAssignees)
        {
            ModelState.AddModelError(nameof(input.AssigneeIds), "Select active members of this project.");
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
    public async Task<IActionResult> Status(int projectId, int id, [FromForm] ProjectTaskStatus? status, CancellationToken ct) =>
        !ModelState.IsValid || status is null ? BadRequest()
            : Respond(projectId, await tasks.UpdateStatusAsync(projectId, id, UserId, status.Value, ct),
                "Task status updated.");

    [HttpPost]
    public async Task<IActionResult> Review(int projectId, int id, [FromForm] bool? approve, CancellationToken ct) =>
        !ModelState.IsValid || approve is null ? BadRequest()
            : Respond(projectId, await tasks.ReviewAsync(projectId, id, UserId, approve.Value, ct),
                approve.Value ? "Task approved." : "Task returned to in progress.");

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
                    + "<p>Open My projects in TeamTrack to view the task.</p>");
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

    private IActionResult Respond(int projectId, TaskResult result, string message)
    {
        if (result == TaskResult.NotFound)
        {
            return NotFound();
        }

        TempData["TaskNotice"] = result switch
        {
            TaskResult.Success => message,
            TaskResult.ReadOnly => "This project is read-only.",
            _ => "This action is unavailable for the task's current status."
        };
        return RedirectToAction(nameof(Index), new { projectId });
    }
}

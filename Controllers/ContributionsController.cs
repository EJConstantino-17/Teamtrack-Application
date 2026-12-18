using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ContributionsController(
    ApplicationDbContext db,
    UserManager<ApplicationUser> users,
    ContributionService contributions,
    ILogger<ContributionsController> logger) : Controller
{
    private string UserId => users.GetUserId(User)!;

    public async Task<IActionResult> Index(int projectId, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        var members = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.ProjectId == projectId && (actor.IsLeader || member.Id == actor.Id))
            .OrderBy(member => member.RemovedAt.HasValue).ThenBy(member => member.User.FullName)
            .Select(member => new
            {
                member.Id,
                member.User.FullName,
                IsRemoved = member.RemovedAt.HasValue
            }).ToListAsync(ct);
        var assignments = await db.TaskAssignments.AsNoTracking()
            .Where(assignment => assignment.ProjectId == projectId
                && (actor.IsLeader || assignment.ProjectMemberId == actor.Id))
            .OrderByDescending(assignment => assignment.AssignedAt)
            .Select(assignment => new
            {
                assignment.ProjectMemberId,
                Item = new ContributionTask(assignment.Task.Title, assignment.AssignedAt, assignment.CompletedAt)
            }).ToListAsync(ct);
        var submissions = await VisibleDeliverables(actor).OrderByDescending(item => item.SubmittedAt)
            .ThenByDescending(item => item.Id)
            .Select(item => new
            {
                item.SubmittedByMemberId,
                Item = new ContributionSubmission(item.Id, item.Task == null ? null : item.Task.Title,
                    item.OriginalFileName, item.LinkUrl, item.Notes, item.SubmittedAt, item.DeadlineAtSubmission)
            }).ToListAsync(ct);

        var assignmentsByMember = assignments.ToLookup(item => item.ProjectMemberId, item => item.Item);
        var submissionsByMember = submissions.ToLookup(item => item.SubmittedByMemberId, item => item.Item);
        return View(new ContributionWorkspace(projectId, actor.Project.Title,
            await ProjectTaskService.IsReadOnlyAsync(db, actor.Project, ct),
            members.Select(member => new MemberContribution(member.FullName, member.IsRemoved,
                assignmentsByMember[member.Id].ToArray(), submissionsByMember[member.Id].ToArray())).ToArray()));
    }

    // Keep old bookmarks working, while new submissions belong to the task workspace.
    [HttpGet]
    public async Task<IActionResult> Submit(int projectId, CancellationToken ct, int? taskId = null)
    {
        if (await FindMembershipAsync(projectId, ct) is null)
        {
            return NotFound();
        }

        return RedirectToTask(projectId, taskId);
    }

    // A form left open before this update must not bypass task-specific validation.
    // Do not persist its upload; ask the member to submit through the assigned task.
    [HttpPost]
    [RequestSizeLimit(SubmitDeliverableInput.MaxFileBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = SubmitDeliverableInput.MaxFileBytes + 64 * 1024)]
    public async Task<IActionResult> Submit(int projectId, SubmitDeliverableInput input, CancellationToken ct)
    {
        if (await FindMembershipAsync(projectId, ct) is null)
        {
            return NotFound();
        }

        logger.LogDebug("Redirected an old deliverable form to Tasks for project {ProjectId}.", projectId);
        TempData["TaskNotice"] = "Deliverables are now submitted from Tasks. Expand your assigned task and select your file or enter the link again.";
        return RedirectToTask(projectId, input.TaskId);
    }

    [HttpGet]
    public async Task<IActionResult> Download(int projectId, int id, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        var item = await VisibleDeliverables(actor).Where(item => item.Id == id)
            .Select(item => new { item.StorageKey, item.OriginalFileName }).SingleOrDefaultAsync(ct);
        var stream = contributions.OpenFile(item?.StorageKey);
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(stream, "application/octet-stream", item?.OriginalFileName ?? "deliverable");
    }

    private Task<ProjectMember?> FindMembershipAsync(int projectId, CancellationToken ct) =>
        db.ProjectMembers.AsNoTracking().Include(item => item.Project)
            .SingleOrDefaultAsync(item => item.ProjectId == projectId && item.UserId == UserId
                && item.RemovedAt == null, ct);

    private IQueryable<Deliverable> VisibleDeliverables(ProjectMember actor) =>
        db.Deliverables.AsNoTracking().Where(item => item.ProjectId == actor.ProjectId
            && (actor.IsLeader || item.SubmittedByMemberId == actor.Id));

    private IActionResult RedirectToTask(int projectId, int? taskId) =>
        RedirectToAction("Index", "Tasks", new { projectId, openTask = taskId },
            taskId is int id ? $"task-{id}" : null);
}

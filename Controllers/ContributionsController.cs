using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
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
            ProjectWorkspaceService.IsReadOnly(actor.Project),
            members.Select(member => new MemberContribution(member.FullName, member.IsRemoved,
                assignmentsByMember[member.Id].ToArray(), submissionsByMember[member.Id].ToArray())).ToArray()));
    }

    [HttpGet]
    public async Task<IActionResult> Submit(int projectId, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        if (ProjectWorkspaceService.IsReadOnly(actor.Project))
        {
            return ReadOnlyProject(projectId);
        }

        await LoadFormAsync(actor, ct);
        return View(new SubmitDeliverableInput());
    }

    [HttpPost]
    [RequestSizeLimit(SubmitDeliverableInput.MaxFileBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = SubmitDeliverableInput.MaxFileBytes + 64 * 1024)]
    public async Task<IActionResult> Submit(int projectId, SubmitDeliverableInput input, CancellationToken ct)
    {
        var actor = await FindMembershipAsync(projectId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        if (ProjectWorkspaceService.IsReadOnly(actor.Project))
        {
            return ReadOnlyProject(projectId);
        }

        if (ModelState.IsValid)
        {
            try
            {
                var result = await contributions.SubmitAsync(projectId, UserId, input, ct);
                switch (result)
                {
                    case SubmissionResult.Success:
                        TempData["ContributionNotice"] = "Deliverable submitted.";
                        return RedirectToAction(nameof(Index), new { projectId });
                    case SubmissionResult.NotFound:
                        return NotFound();
                    case SubmissionResult.ReadOnly:
                        return ReadOnlyProject(projectId);
                    case SubmissionResult.InvalidTask:
                        ModelState.AddModelError(nameof(input.TaskId), "Choose a task assigned to you in this project.");
                        break;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogError(error, "Could not store a deliverable for project {ProjectId}.", projectId);
                ModelState.AddModelError(string.Empty, "The file could not be stored. Try again.");
            }
        }

        await LoadFormAsync(actor, ct);
        return View(input);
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

    private async Task LoadFormAsync(ProjectMember actor, CancellationToken ct)
    {
        var tasks = await db.TaskAssignments.AsNoTracking()
            .Where(item => item.ProjectId == actor.ProjectId && item.ProjectMemberId == actor.Id
                && item.UnassignedAt == null)
            .OrderBy(item => item.Task.Title)
            .Select(item => new { Id = item.ProjectTaskId, item.Task.Title }).ToListAsync(ct);
        ViewData["ProjectId"] = actor.ProjectId;
        ViewData["Tasks"] = new SelectList(tasks, "Id", "Title");
    }

    private IActionResult ReadOnlyProject(int projectId)
    {
        TempData["ContributionNotice"] = "This project is read-only.";
        return RedirectToAction(nameof(Index), new { projectId });
    }
}

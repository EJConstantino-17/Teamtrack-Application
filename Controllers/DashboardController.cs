using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Controllers;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class DashboardController(ApplicationDbContext db, UserManager<ApplicationUser> users) : Controller
{
    private const int PreviewCount = 5;

    public async Task<IActionResult> Index(int projectId, CancellationToken ct)
    {
        var userId = users.GetUserId(User);
        var memberships = db.ProjectMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null);
        var actor = await memberships.Include(member => member.User)
            .Include(member => member.Project).ThenInclude(project => project.Group)
            .SingleOrDefaultAsync(member => member.ProjectId == projectId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        var projects = await memberships.OrderBy(member => member.Project.Title)
            .ThenBy(member => member.ProjectId)
            .Select(member => new DashboardProjectOption(member.ProjectId, member.Project.Title, member.Project.Group.Name))
            .ToListAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var tasks = db.ProjectTasks.AsNoTracking().Where(task => task.ProjectId == projectId);
        var totals = await tasks.GroupBy(task => task.Status)
            .Select(group => new
            {
                Status = group.Key,
                Count = group.Count(),
                Overdue = group.Count(task => task.Status != ProjectTaskStatus.Done && task.Deadline < now)
            }).ToDictionaryAsync(row => row.Status, ct);

        var openTasks = tasks.Where(task => task.Status != ProjectTaskStatus.Done)
            .OrderBy(task => task.Deadline).ThenBy(task => task.Id);
        var overdue = await DeadlinePreviewAsync(openTasks.Where(task => task.Deadline < now), ct);
        var upcoming = await DeadlinePreviewAsync(openTasks.Where(task => task.Deadline >= now), ct);

        var completed = await tasks.Where(task => task.Status == ProjectTaskStatus.Done && task.ApprovedAt.HasValue)
            .OrderByDescending(task => task.ApprovedAt).ThenByDescending(task => task.Id)
            .Take(PreviewCount)
            .Select(task => new DashboardTask(task.Title, task.ApprovedAt!.Value,
                db.TaskAssignments.Where(assignment => assignment.ProjectId == projectId
                    && assignment.ProjectTaskId == task.Id && assignment.CompletedAt.HasValue)
                    .OrderBy(assignment => assignment.Member.User.FullName)
                    .Select(assignment => assignment.Member.User.FullName).ToList()))
            .ToListAsync(ct);

        var activity = await db.ProjectActivities.AsNoTracking().Where(item => item.ProjectId == projectId)
            .OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id)
            .Take(PreviewCount)
            .Select(item => new DashboardActivity(item.Actor.User.FullName, item.Description, item.OccurredAt))
            .ToListAsync(ct);

        var project = actor.Project;
        return View(new ProjectDashboard(projectId, project.Title, project.Group.Name, project.TargetEndDate,
            project.ArchivedAt.HasValue ? "Archived" : project.CompletedAt.HasValue ? "Completed" : "Active",
            actor.IsLeader && !ProjectWorkspaceService.IsReadOnly(project), actor.User.FullName, actor.IsLeader, now, projects,
            totals.GetValueOrDefault(ProjectTaskStatus.NotStarted)?.Count ?? 0,
            totals.GetValueOrDefault(ProjectTaskStatus.InProgress)?.Count ?? 0,
            totals.GetValueOrDefault(ProjectTaskStatus.ForReview)?.Count ?? 0,
            totals.GetValueOrDefault(ProjectTaskStatus.Done)?.Count ?? 0,
            totals.Values.Sum(row => row.Overdue), overdue, upcoming, completed, activity));
    }

    private Task<List<DashboardTask>> DeadlinePreviewAsync(IQueryable<ProjectTask> tasks, CancellationToken ct) =>
        tasks.Take(PreviewCount).Select(task => new DashboardTask(task.Title, task.Deadline,
            db.TaskAssignments.Where(assignment => assignment.ProjectId == task.ProjectId
                && assignment.ProjectTaskId == task.Id && assignment.UnassignedAt == null
                && assignment.Member.RemovedAt == null)
                .OrderBy(assignment => assignment.Member.User.FullName)
                .Select(assignment => assignment.Member.User.FullName).ToList()))
            .ToListAsync(ct);
}

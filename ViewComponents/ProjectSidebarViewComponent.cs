using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;

namespace TeamTrack.ViewComponents;

public sealed class ProjectSidebarViewComponent(ApplicationDbContext db, UserManager<ApplicationUser> users)
    : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync(int projectId)
    {
        var userId = users.GetUserId(HttpContext.User);
        var memberships = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null)
            .OrderBy(member => member.Project.Title).ThenBy(member => member.ProjectId)
            .Select(member => new
            {
                Project = new ProjectSidebarOption(member.ProjectId, member.Project.Title, member.Project.Group.Name),
                member.User.FullName,
                member.IsLeader
            }).ToListAsync(HttpContext.RequestAborted);
        var active = memberships.SingleOrDefault(item => item.Project.Id == projectId);
        return active is null
            ? Content(string.Empty)
            : View(new ProjectSidebarModel(projectId, active.Project.Title, active.Project.GroupName,
                active.FullName, active.IsLeader, memberships.Select(item => item.Project).ToArray()));
    }
}

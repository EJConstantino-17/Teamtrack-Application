using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;

namespace TeamTrack.Controllers;

[Authorize]
public class ProjectsController(ApplicationDbContext dbContext, UserManager<ApplicationUser> userManager) : Controller
{
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var userId = userManager.GetUserId(User);
        var projects = await dbContext.ProjectMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null)
            .OrderBy(member => member.Project.Title)
            .Select(member => new ProjectListItem(member.Project.Title, member.Project.Group.Name))
            .ToListAsync(cancellationToken);
        return View(projects);
    }
}

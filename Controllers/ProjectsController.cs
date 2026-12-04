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
public class ProjectsController(
    ApplicationDbContext db,
    UserManager<ApplicationUser> users,
    ProjectWorkspaceService workspaces,
    IEmailSender emailSender,
    IConfiguration configuration,
    IWebHostEnvironment environment,
    ILogger<ProjectsController> logger) : Controller
{
    private string UserId => users.GetUserId(User)!;

    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var projects = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.UserId == UserId && member.RemovedAt == null)
            .OrderBy(member => member.Project.Title)
            .Select(member => new ProjectListItem(member.ProjectId, member.Project.Title, member.Project.Group.Name,
                member.Project.CompletedAt.HasValue, member.Project.ArchivedAt.HasValue))
            .ToListAsync(ct);
        return View(projects);
    }

    [HttpGet]
    public async Task<IActionResult> Create(int? groupId, CancellationToken ct)
    {
        await LoadGroupsAsync(ct);
        return View(new CreateProjectInput { GroupId = groupId });
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateProjectInput input, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            await LoadGroupsAsync(ct);
            return View(input);
        }

        var id = await workspaces.CreateAsync(input, UserId, ct);
        return id is int projectId ? RedirectToAction(nameof(Details), new { id = projectId }) : NotFound();
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Details(int id, CancellationToken ct)
    {
        var membership = await db.ProjectMembers.AsNoTracking()
            .Include(member => member.Project).ThenInclude(project => project.Group)
            .SingleOrDefaultAsync(member => member.ProjectId == id && member.UserId == UserId
                && member.RemovedAt == null, ct);
        if (membership is null)
        {
            return NotFound();
        }

        var members = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.ProjectId == id && member.RemovedAt == null)
            .OrderByDescending(member => member.IsLeader).ThenBy(member => member.User.FullName)
            .Select(member => new ProjectMemberListItem(member.Id, member.User.FullName, member.IsLeader))
            .ToListAsync(ct);
        return View(new ProjectWorkspace(membership.Project, members, membership.IsLeader,
            ProjectWorkspaceService.MemberLimit));
    }

    [HttpPost]
    public async Task<IActionResult> Invite(int id, string? recipient, CancellationToken ct)
    {
        if (!await db.ProjectMembers.AnyAsync(member => member.ProjectId == id && member.UserId == UserId
            && member.RemovedAt == null && member.IsLeader, ct))
        {
            return NotFound();
        }

        if (recipient?.Length > 256)
        {
            return Notice(id, "Enter a valid email address or username.");
        }

        recipient = recipient?.Trim();
        string? email = null;
        ApplicationUser? account = null;
        if (!string.IsNullOrEmpty(recipient))
        {
            if (MailAddress.TryCreate(recipient, out var address) && address.Address == recipient)
            {
                account = await users.FindByEmailAsync(recipient);
                email = account?.Email ?? recipient;
            }
            else
            {
                account = await users.FindByNameAsync(recipient);
                if (account?.Email is null)
                {
                    return Notice(id, "No account was found for that username.");
                }

                email = account.Email;
            }
        }

        var (result, code) = await workspaces.InviteAsync(id, UserId, email, account?.Id, ct);
        if (result != WorkspaceResult.Success)
        {
            return WorkspaceResponse(id, result, string.Empty);
        }

        var link = BuildJoinLink(code!);
        TempData[$"InviteLink:{id}"] = link;
        if (email is null)
        {
            return Notice(id, "Invitation created. Share this one-time link with your teammate.");
        }

        if (!Uri.TryCreate(link, UriKind.Absolute, out var absoluteLink)
            || absoluteLink.Scheme is not ("https" or "http"))
        {
            return Notice(id, "Invitation created. Configure the app's public HTTPS address for email delivery.");
        }

        try
        {
            await emailSender.SendEmailAsync(email, "TeamTrack project invitation",
                $"<p>You have been invited to join a TeamTrack project.</p><p><a href=\"{HtmlEncoder.Default.Encode(link)}\">Review the invitation</a></p>");
            return Notice(id, "Invitation email submitted for delivery.");
        }
        catch (Exception exception) when (exception is SmtpException or IOException
            or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            logger.LogError("Project invitation email delivery failed ({ErrorType}).", exception.GetType().Name);
            return Notice(id, "Invitation created. Email delivery failed, so share the link directly.");
        }
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Join(string? code, CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        var invitation = await workspaces.PreviewAsync(code, user.Email, ct);
        if (invitation is null)
        {
            return NotFound();
        }

        ViewData["Code"] = code;
        return View(invitation);
    }

    [HttpPost, ActionName(nameof(Join))]
    public async Task<IActionResult> AcceptInvitation(string? code, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        var (result, id) = await workspaces.AcceptAsync(code, user.Id, user.Email, ct);
        if (result == WorkspaceResult.Success)
        {
            return Notice(id, "You joined the project.");
        }

        if (result == WorkspaceResult.NotFound)
        {
            return NotFound();
        }

        TempData["WorkspaceNotice"] = MessageFor(result);
        return RedirectToAction(nameof(Join), new { code });
    }

    [HttpPost]
    public async Task<IActionResult> RemoveMember(int id, int memberId, CancellationToken ct) =>
        WorkspaceResponse(id, await workspaces.RemoveAsync(id, memberId, UserId, ct), "Member removed.");

    [HttpPost]
    public async Task<IActionResult> TransferLeadership(int id, int memberId, CancellationToken ct) =>
        WorkspaceResponse(id, await workspaces.TransferLeadershipAsync(id, memberId, UserId, ct),
            "Project leadership transferred.");

    [HttpPost]
    public async Task<IActionResult> Complete(int id, CancellationToken ct) =>
        WorkspaceResponse(id, await workspaces.CloseAsync(id, false, UserId, ct), "Project marked as completed.");

    [HttpPost]
    public async Task<IActionResult> Archive(int id, CancellationToken ct) =>
        WorkspaceResponse(id, await workspaces.CloseAsync(id, true, UserId, ct), "Project archived.");

    private async Task LoadGroupsAsync(CancellationToken ct)
    {
        var groups = await db.ProjectGroups.AsNoTracking().Where(group => group.CreatedById == UserId)
            .OrderBy(group => group.Name).ToListAsync(ct);
        ViewData["Groups"] = new SelectList(groups, nameof(ProjectGroup.Id), nameof(ProjectGroup.Name));
    }

    private string BuildJoinLink(string code)
    {
        var path = Url.Action(nameof(Join), new { code })!;
        if (Uri.TryCreate(configuration["IdentityEmail:PublicBaseUrl"], UriKind.Absolute, out var origin)
            && origin.Scheme == Uri.UriSchemeHttps)
        {
            return new Uri(origin, path).AbsoluteUri;
        }

        return environment.IsDevelopment() ? $"{Request.Scheme}://{Request.Host}{path}" : path;
    }

    private IActionResult WorkspaceResponse(int id, WorkspaceResult result, string success) =>
        result == WorkspaceResult.NotFound ? NotFound()
            : Notice(id, result == WorkspaceResult.Success ? success : MessageFor(result));

    private IActionResult Notice(int id, string message)
    {
        TempData["WorkspaceNotice"] = message;
        return RedirectToAction(nameof(Details), new { id });
    }

    private static string MessageFor(WorkspaceResult result) => result switch
    {
        WorkspaceResult.Full => "The project has reached its 12-member limit.",
        WorkspaceResult.ReadOnly => "This project is read-only.",
        WorkspaceResult.ReassignmentRequired => "Reassign this member's open tasks before removing them.",
        WorkspaceResult.EvaluationOpen => "Membership changes are paused while peer evaluation is open.",
        WorkspaceResult.AlreadyMember => "That person is already a project member.",
        _ => "This invitation is no longer available."
    };
}

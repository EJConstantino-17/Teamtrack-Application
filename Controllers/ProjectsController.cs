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

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        return user is null ? Challenge() : View(await BuildIndexModelAsync(user.Id, ct));
    }

    [HttpPost]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> ReviewInvitationCode(string? invitationCode, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (InvitationCodeParser.TryParse(invitationCode, out var code))
        {
            // Extract the secret code; never navigate to a pasted URL's host.
            return RedirectToAction(nameof(Join), new { code });
        }

        var displayValue = invitationCode is { Length: > InvitationCodeParser.MaximumInputLength }
            ? invitationCode[..InvitationCodeParser.MaximumInputLength] : invitationCode;
        ModelState.SetModelValue(nameof(MyProjectsViewModel.InvitationCode), displayValue, displayValue);
        ModelState.AddModelError(nameof(MyProjectsViewModel.InvitationCode),
            "Paste the full invitation code or a valid TeamTrack invitation link from your project leader.");
        return View(nameof(Index), await BuildIndexModelAsync(user.Id, ct, displayValue));
    }

    private async Task<MyProjectsViewModel> BuildIndexModelAsync(
        string userId, CancellationToken ct, string? invitationCode = null)
    {
        var projects = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.RemovedAt == null)
            .OrderBy(member => member.Project.Title)
            .Select(member => new ProjectListItem(member.ProjectId, member.Project.Title, member.Project.Group.Name,
                member.Project.CompletedAt.HasValue, member.Project.ArchivedAt.HasValue))
            .ToListAsync(ct);
        return new MyProjectsViewModel { Projects = projects, InvitationCode = invitationCode };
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

        if (string.IsNullOrWhiteSpace(recipient))
        {
            return Notice(id, "Enter the registered email address or username of the teammate you want to invite.");
        }

        if (recipient.Length > 256)
        {
            return Notice(id, "Enter an email address or username with no more than 256 characters.");
        }

        recipient = recipient.Trim();
        var account = MailAddress.TryCreate(recipient, out var address) && address.Address == recipient
            ? await users.FindByEmailAsync(recipient)
            : await users.FindByNameAsync(recipient);
        if (account is null || string.IsNullOrWhiteSpace(account.Email))
        {
            return Notice(id, "That email address or username is not registered. Ask your teammate to create a TeamTrack account first.");
        }

        var email = account.Email;
        var (result, code) = await workspaces.InviteAsync(id, UserId, email, account.Id, ct);
        if (result != WorkspaceResult.Success)
        {
            return WorkspaceResponse(id, result, string.Empty);
        }

        var link = BuildJoinLink(code!);
        TempData[$"InviteLink:{id}"] = link;
        TempData[$"InviteCode:{id}"] = code;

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

        var invitation = await workspaces.PreviewAsync(code, user.Id, user.Email, ct);
        if (invitation is null)
        {
            return InvitationNotice("This invitation code is invalid or was not sent to your account.", "warning");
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
            return InvitationNotice("This invitation code is invalid or was not sent to your account.", "warning");
        }

        TempData["WorkspaceNotice"] = MessageFor(result);
        return RedirectToAction(nameof(Join), new { code });
    }

    [HttpPost]
    public async Task<IActionResult> RejectInvitation(string? code, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        var result = await workspaces.RejectAsync(code, user.Id, user.Email, ct);
        if (result == WorkspaceResult.Success)
        {
            return InvitationNotice("Invitation rejected. You have not joined the project.", "success");
        }

        if (result == WorkspaceResult.NotFound)
        {
            return InvitationNotice("This invitation code is invalid or was not sent to your account.", "warning");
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

    private IActionResult InvitationNotice(string message, string kind)
    {
        TempData["InvitationNotice"] = message;
        TempData["InvitationNoticeKind"] = kind;
        return RedirectToAction(nameof(Index));
    }

    private static string MessageFor(WorkspaceResult result) => result switch
    {
        WorkspaceResult.Full => "The project has reached its 12-member limit.",
        WorkspaceResult.ReadOnly => "This project is read-only.",
        WorkspaceResult.ReassignmentRequired => "Reassign this member's open tasks before removing them.",
        WorkspaceResult.EvaluationOpen => "Membership changes are paused while peer evaluation is open.",
        WorkspaceResult.AlreadyMember => "That person is already a project member.",
        WorkspaceResult.RecipientNotRegistered => "That user is not registered. Enter the email address or username of an existing TeamTrack account.",
        WorkspaceResult.ProjectDeadlinePassed => "The project deadline has passed. New invitations cannot be created.",
        _ => "This invitation is no longer available."
    };
}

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
public class ProjectsController(
    ApplicationDbContext db,
    UserManager<ApplicationUser> users,
    ProjectWorkspaceService workspaces,
    GroupWorkspaceService? groups = null) : Controller
{
    private string UserId => users.GetUserId(User)!;
    private readonly GroupWorkspaceService groupWorkspaces = groups ?? new GroupWorkspaceService(db);

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Index(CancellationToken ct, int? groupId = null)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Challenge();
        return View(new MyProjectsViewModel
        {
            Groups = await groupWorkspaces.GetTracksAsync(user.Id, ct),
            FormerGroups = await groupWorkspaces.GetFormerGroupsAsync(user.Id, ct),
            GroupInvitations = await groupWorkspaces.GetInvitationsAsync(user.Id, ct),
            ExpandedGroupId = groupId
        });
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Create(int? groupId, CancellationToken ct)
    {
        if (groupId is null or <= 0)
        {
            TempData["GroupNotice"] = "Create or select a group before creating a project.";
            return RedirectToAction(nameof(Index));
        }
        var group = await groupWorkspaces.GetDetailsAsync(groupId.Value, UserId, ct);
        if (group is null) return NotFound();
        if (!group.Group.IsManager) return Forbid();
        if (!group.Group.CanCreate)
        {
            TempData["GroupNotice"] = "Restore the group or confirm its roster before creating a project.";
            return RedirectToAction("Details", "Groups", new { id = groupId });
        }
        ViewData["SelectedGroup"] = group.Group;
        return View(new CreateProjectInput { GroupId = groupId });
    }

    [HttpPost]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Create(CreateProjectInput input, CancellationToken ct)
    {
        if (input.GroupId is null or <= 0)
        {
            TempData["GroupNotice"] = "Create or select a group before creating a project.";
            return RedirectToAction(nameof(Index));
        }
        var group = await groupWorkspaces.GetDetailsAsync(input.GroupId.Value, UserId, ct);
        if (group is null) return NotFound();
        if (!group.Group.IsManager) return Forbid();
        if (!group.Group.CanCreate)
        {
            TempData["GroupNotice"] = "Restore the group or confirm its roster before creating a project.";
            return RedirectToAction("Details", "Groups", new { id = input.GroupId });
        }
        ViewData["SelectedGroup"] = group.Group;
        if (!ModelState.IsValid) return View(input);

        var result = await groupWorkspaces.CreateProjectAsync(input, UserId, ct);
        if (result.Succeeded && result.ProjectId is int projectId)
            return RedirectToAction(nameof(Details), new { id = projectId });
        if (result.Status == GroupStatus.NotFound) return NotFound();
        if (result.Status == GroupStatus.Forbidden) return Forbid();
        ModelState.AddModelError(string.Empty, result.Message ?? "The project could not be created. Refresh and try again.");
        return View(input);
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
        var group = (await groupWorkspaces.GetDetailsAsync(membership.Project.ProjectGroupId, UserId, ct))?.Group;
        var canAdd = membership.IsLeader && membership.Project.ArchivedAt is null && membership.Project.CompletedAt is null
            && group is { IsArchived: false, NeedsRosterReview: false };
        var evaluation = await db.PeerEvaluations.AsNoTracking().SingleOrDefaultAsync(e => e.ProjectId == id, ct);
        var evaluationOpen = evaluation is { ClosedAt: null };
        var available = canAdd && !evaluationOpen && members.Count < ProjectWorkspaceService.MemberLimit
            ? await workspaces.GetAvailableMembersAsync(id, membership.Project.ProjectGroupId, ct) : [];
        return View(new ProjectWorkspace(membership.Project, members, membership.IsLeader,
            ProjectWorkspaceService.MemberLimit)
        {
            CanViewGroup = group is not null,
            CanCreateInGroup = group?.CanCreate == true,
            CanAddGroupMembers = canAdd,
            EvaluationOpen = evaluationOpen,
            EvaluationClosed = evaluation?.ClosedAt is not null,
            AvailableMembers = available
        });
    }

    [HttpPost]
    public async Task<IActionResult> AddMembers(int id, List<string>? memberUserIds, CancellationToken ct)
    {
        if (!ModelState.IsValid || memberUserIds is not { Count: > 0 }) return BadRequest();
        var result = await workspaces.AddGroupMembersAsync(id, UserId, memberUserIds, ct);
        return WorkspaceResponse(id, result, memberUserIds.Count == 1
            ? "Added one project member." : $"Added {memberUserIds.Count} project members.");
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
        if (invitation is null || invitation.IncludeGroupMembership)
        {
            return InvitationNotice("This invitation is no longer available to your account.", "warning");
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

        if (!await workspaces.IsProjectOnlyInvitationAsync(code, ct))
        {
            return InvitationNotice("This invitation is unavailable. Check My Tracks for group invitations.", "warning");
        }

        var (result, id) = await workspaces.AcceptAsync(code, user.Id, user.Email, ct);
        if (result == WorkspaceResult.Success)
        {
            return Notice(id, "Invitation accepted.");
        }

        if (result == WorkspaceResult.NotFound)
        {
            return InvitationNotice("This invitation is no longer available to your account.", "warning");
        }

        var preview = await workspaces.PreviewAsync(code, user.Id, user.Email, ct);
        TempData["WorkspaceNotice"] = preview?.UnavailableReason ?? MessageFor(result);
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

        if (!await workspaces.IsProjectOnlyInvitationAsync(code, ct))
        {
            return InvitationNotice("This invitation is unavailable. Check My Tracks for group invitations.", "warning");
        }

        var result = await workspaces.RejectAsync(code, user.Id, user.Email, ct);
        if (result == WorkspaceResult.Success)
        {
            return InvitationNotice("Invitation rejected. Your existing project and group memberships have not changed.", "success");
        }

        if (result == WorkspaceResult.NotFound)
        {
            return InvitationNotice("This invitation is no longer available to your account.", "warning");
        }

        var preview = await workspaces.PreviewAsync(code, user.Id, user.Email, ct);
        TempData["WorkspaceNotice"] = preview?.UnavailableReason ?? MessageFor(result);
        return RedirectToAction(nameof(Join), new { code });
    }

    [HttpPost]
    public async Task<IActionResult> RemoveMember(int id, int memberId, CancellationToken ct, [FromForm] bool confirmed = false) =>
        confirmed ? WorkspaceResponse(id, await workspaces.RemoveAsync(id, memberId, UserId, ct), "Member removed from this project.")
            : Notice(id, "Confirm the member removal first.");

    [HttpPost]
    public async Task<IActionResult> TransferLeadership(int id, int memberId, CancellationToken ct) =>
        WorkspaceResponse(id, await workspaces.TransferLeadershipAsync(id, memberId, UserId, ct),
            "Project leadership transferred.");

    [HttpPost]
    public async Task<IActionResult> Complete(int id, CancellationToken ct, [FromForm] bool confirmed = false)
    {
        if (!confirmed)
        {
            return Notice(id, "Confirm that you want to mark the project as completed.");
        }

        return WorkspaceResponse(id, await workspaces.CloseAsync(id, false, UserId, ct), "Project marked as completed.");
    }

    [HttpPost]
    public async Task<IActionResult> Archive(int id, CancellationToken ct) =>
        WorkspaceResponse(id, await workspaces.CloseAsync(id, true, UserId, ct), "Project archived.");

    [HttpPost]
    public async Task<IActionResult> Unarchive(int id, CancellationToken ct) =>
        WorkspaceResponse(id, await workspaces.UnarchiveAsync(id, UserId, ct), "Project unarchived.");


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
        WorkspaceResult.AlreadyArchived => "This project is already archived.",
        WorkspaceResult.NotArchived => "This project is not archived.",
        WorkspaceResult.GroupArchived => "A group manager must restore the group before you can unarchive this project.",
        WorkspaceResult.InvalidRoster => "Select current group members who are not already on this project.",
        WorkspaceResult.ReassignmentRequired => "Reassign this member's open tasks before removing them.",
        WorkspaceResult.EvaluationRequired => "Finish peer evaluation before marking this project completed.",
        WorkspaceResult.EvaluationOpen => "Close peer evaluation before changing membership, completing or archiving the project.",
        WorkspaceResult.AlreadyMember => "That person is already a project member.",
        WorkspaceResult.RecipientNotRegistered => "That user is not registered. Enter the email address or username of an existing TeamTrack account.",
        WorkspaceResult.ProjectDeadlinePassed => "The project deadline has passed. New invitations cannot be created.",
        _ => "This invitation is no longer available."
    };
}

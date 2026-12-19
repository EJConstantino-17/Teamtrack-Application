using System.Net.Mail;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class GroupsController(
    GroupWorkspaceService groups,
    UserManager<ApplicationUser> users,
    IEmailSender emailSender,
    ILogger<GroupsController> logger) : Controller
{
    [HttpGet]
    public IActionResult Index() => RedirectToAction("Index", "Projects");

    [HttpGet]
    public IActionResult Create() => string.IsNullOrWhiteSpace(users.GetUserId(User))
        ? Challenge() : View(new CreateGroupInput());

    [HttpPost]
    public async Task<IActionResult> Create(CreateGroupInput input, CancellationToken ct = default)
    {
        var userId = users.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId)) return Challenge();
        if (!ModelState.IsValid) return View(input);

        var result = await groups.CreateGroupAsync(input, userId, ct);
        if (result.Succeeded)
        {
            TempData["GroupNotice"] = "Group created. You can now create its first project.";
            return RedirectToAction("Index", "Projects", new { groupId = result.GroupId });
        }
        if (result.Status == GroupStatus.Forbidden) return Forbid();
        ModelState.AddModelError(result.Status == GroupStatus.ConfirmSeparateGroup
            ? nameof(CreateGroupInput.ConfirmSeparateGroup) : nameof(CreateGroupInput.GroupName),
            result.Message ?? FailureMessage(result.Status));
        if (result.ExistingGroupId is int matchId)
        {
            ViewData["MatchingGroup"] = (await groups.GetChoicesAsync(userId, ct)).SingleOrDefault(group => group.Id == matchId);
        }
        ViewData["ConfirmSeparateGroup"] = result.Status == GroupStatus.ConfirmSeparateGroup;
        return View(input);
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken ct = default)
    {
        var userId = users.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        return await DetailsViewAsync(id, userId, ct);
    }

    [HttpPost]
    public async Task<IActionResult> Invite(int id, string? recipient, CancellationToken ct)
    {
        var userId = users.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId)) return Challenge();
        recipient = recipient?.Trim();
        if (!ModelState.IsValid || string.IsNullOrEmpty(recipient) || recipient.Length > 256)
        {
            ModelState.AddModelError(nameof(recipient), "Enter a registered email or username of up to 256 characters.");
            return await DetailsViewAsync(id, userId, ct);
        }

        var (result, email) = await groups.InviteAsync(id, userId, users.NormalizeName(recipient)!, ct);
        if (result.Status == GroupStatus.NotFound) return NotFound();
        if (result.Status == GroupStatus.Forbidden) return Forbid();
        if (!result.Succeeded)
        {
            ModelState.AddModelError(nameof(recipient), result.Message ?? FailureMessage(result.Status));
            return await DetailsViewAsync(id, userId, ct);
        }

        var notice = "Invitation created. Your teammate can respond in My Tracks.";
        try
        {
            await emailSender.SendEmailAsync(email!, "TeamTrack group invitation",
                "<p>You have a new group invitation. Sign in to TeamTrack and open My Tracks to accept or decline it within seven days.</p>");
        }
        catch (Exception ex) when (ex is SmtpException or IOException or UnauthorizedAccessException
            or InvalidOperationException or FormatException)
        {
            logger.LogError("Group invitation email delivery failed ({ErrorType}).", ex.GetType().Name);
            notice += " The email notification could not be sent.";
        }
        TempData["GroupNotice"] = notice;
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Respond(int id, [FromForm] bool? accept, CancellationToken ct)
    {
        var userId = users.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId)) return Challenge();
        if (!ModelState.IsValid || !accept.HasValue) return BadRequest();
        var result = await groups.RespondAsync(id, userId, accept.Value, ct);
        if (result.Succeeded && accept.Value)
        {
            TempData["GroupNotice"] = "You joined the group. Your projects are listed below.";
            return RedirectToAction(nameof(Details), new { id = result.GroupId });
        }
        TempData["InvitationNoticeKind"] = result.Succeeded ? "success" : "warning";
        TempData["InvitationNotice"] = result.Status switch
        {
            GroupStatus.Success => "Group invitation declined.",
            GroupStatus.NotFound => "This invitation is no longer available to your account.",
            _ => result.Message ?? FailureMessage(result.Status)
        };
        return RedirectToAction("Index", "Projects");
    }

    [HttpPost]
    public Task<IActionResult> ConfirmRoster(int id, List<string>? memberUserIds, CancellationToken ct = default) =>
        ExecuteAsync(id, userId => groups.ConfirmRosterAsync(id, memberUserIds ?? [], userId, ct),
            "Group roster confirmed. New projects will include these current group members.", "memberUserIds", ct);

    [HttpPost]
    public Task<IActionResult> Rename(int id, string? name, CancellationToken ct = default) =>
        ExecuteAsync(id, userId => groups.RenameAsync(id, name, userId, ct),
            "Group name updated.", nameof(name), ct);

    [HttpPost]
    public Task<IActionResult> TransferManagement(int id, string? successorUserId, CancellationToken ct = default) =>
        ExecuteAsync(id, userId => groups.TransferManagementAsync(id, successorUserId, userId, ct),
            "Group management transferred. Project leadership has not changed.", nameof(successorUserId), ct);

    [HttpPost]
    public Task<IActionResult> RemoveMember(int id, string? memberUserId, CancellationToken ct = default, [FromForm] bool confirmed = false)
    {
        if (!confirmed) ModelState.AddModelError(string.Empty, "Confirm the member removal first.");
        return ExecuteAsync(id, userId => groups.RemoveMemberAsync(id, memberUserId, userId, ct),
            "Member removed from the group and all its projects.", nameof(memberUserId), ct);
    }

    [HttpPost]
    public Task<IActionResult> Leave(int id, CancellationToken ct = default, [FromForm] bool confirmed = false)
    {
        if (!confirmed) ModelState.AddModelError(string.Empty, "Confirm that you want to leave first.");
        return ExecuteAsync(id, userId => groups.LeaveAsync(id, userId, ct),
            "You left the group and all its projects.", string.Empty, ct, redirectToIndex: true);
    }

    [HttpPost]
    public Task<IActionResult> Archive(int id, CancellationToken ct = default) =>
        ExecuteAsync(id, userId => groups.SetArchivedAsync(id, true, userId, ct),
            "Group archived. Closed project records are preserved.", string.Empty, ct);

    [HttpPost]
    public Task<IActionResult> Restore(int id, CancellationToken ct = default) =>
        ExecuteAsync(id, userId => groups.SetArchivedAsync(id, false, userId, ct),
            "Group restored.", string.Empty, ct);

    private async Task<IActionResult> ExecuteAsync(
        int id,
        Func<string, Task<GroupOperationResult>> operation,
        string success,
        string errorKey,
        CancellationToken ct,
        bool redirectToIndex = false)
    {
        var userId = users.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }
        if (id <= 0)
        {
            return NotFound();
        }
        if (!ModelState.IsValid)
        {
            return await DetailsViewAsync(id, userId, ct);
        }

        var result = await operation(userId);
        if (result.Status == GroupStatus.NotFound)
        {
            return NotFound();
        }
        if (result.Status == GroupStatus.Forbidden)
        {
            return Forbid();
        }
        if (result.Status == GroupStatus.Success)
        {
            TempData["GroupNotice"] = result.Message ?? success;
            return redirectToIndex
                ? RedirectToAction(nameof(Index))
                : RedirectToAction(nameof(Details), new { id });
        }

        ModelState.AddModelError(errorKey, result.Message ?? FailureMessage(result.Status));
        ViewData["ExistingGroupId"] = result.ExistingGroupId;
        return await DetailsViewAsync(id, userId, ct);
    }

    private async Task<IActionResult> DetailsViewAsync(int id, string userId, CancellationToken ct)
    {
        if (id <= 0)
        {
            return NotFound();
        }
        var model = await groups.GetDetailsAsync(id, userId, ct);
        return model is null ? NotFound() : View(nameof(Details), model);
    }

    private static string FailureMessage(GroupStatus status) => status switch
    {
        GroupStatus.Archived => "Restore this group before changing its roster or creating projects.",
        GroupStatus.NeedsRosterReview => "Review and confirm the group's current members first.",
        GroupStatus.DuplicateName => "Another group created by the same account already uses that name.",
        GroupStatus.ConfirmSeparateGroup => "Confirm that this is a separate group before continuing.",
        GroupStatus.Full => "A group can include up to 12 current members.",
        GroupStatus.ActiveProjects => "Complete or archive all active projects before archiving the group.",
        GroupStatus.TransferRequired => "Transfer group management to another current member before leaving.",
        GroupStatus.Conflict => "The group changed while this request was being handled. Refresh the page and try again.",
        _ => "Review the submitted details and try again."
    };
}

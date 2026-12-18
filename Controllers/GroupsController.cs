using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class GroupsController(
    GroupWorkspaceService groups,
    UserManager<ApplicationUser> users) : Controller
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
    public Task<IActionResult> RemoveMember(int id, string? memberUserId, CancellationToken ct = default) =>
        ExecuteAsync(id, userId => groups.RemoveMemberAsync(id, memberUserId, userId, ct),
            "Member removed from the group for future projects. Existing project memberships have not changed.", nameof(memberUserId), ct);

    [HttpPost]
    public Task<IActionResult> Leave(int id, CancellationToken ct = default) =>
        ExecuteAsync(id, userId => groups.LeaveAsync(id, userId, ct),
            "You left the group. Your existing project memberships have not changed.", string.Empty, ct, redirectToIndex: true);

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

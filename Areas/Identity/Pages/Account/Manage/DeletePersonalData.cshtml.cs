using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TeamTrack.Areas.Identity.Pages.Account;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Areas.Identity.Pages.Account.Manage;

[Authorize]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DeletePersonalDataModel(
    UserManager<ApplicationUser> userManager,
    SignInManager<ApplicationUser> signInManager,
    IAccountDeletionService accountDeletion) : PageModel
{
    private const string PasswordKey = "Input.Password";
    private const string ConfirmationKey = "Input.ConfirmDeletion";

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public AccountDeletionEligibility Eligibility { get; private set; } = new(false, false, []);
    public bool RequirePassword => Eligibility.RequirePassword;
    public bool CanDelete => Eligibility.CanDelete;
    public IReadOnlyList<AccountDeletionBlocker> Blockers => Eligibility.Blockers;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct = default)
    {
        var userId = userManager.GetUserId(User);
        return string.IsNullOrWhiteSpace(userId)
            ? await SignOutAndReturnToLoginAsync()
            : await ReloadPageAsync(userId, ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct = default)
    {
        var userId = userManager.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId))
        {
            ClearPostedPassword();
            return await SignOutAndReturnToLoginAsync();
        }

        if (!Input.ConfirmDeletion)
        {
            ModelState.AddModelError(ConfirmationKey,
                "Confirm that you understand the effects of deleting your account.");
        }

        if (!ModelState.IsValid)
        {
            var hadPasswordError = ModelState.TryGetValue(PasswordKey, out var passwordState)
                && passwordState.Errors.Count > 0;
            ClearPostedPassword();
            if (hadPasswordError)
            {
                ModelState.AddModelError(PasswordKey, "Please enter your password again.");
            }
            return await ReloadPageAsync(userId, ct);
        }

        AccountDeletionResult result;
        try
        {
            // Password verification and responsibility checks belong to the service transaction.
            result = await accountDeletion.DeleteAsync(userId,
                new AccountDeletionRequest(Input.ConfirmDeletion, Input.Password), ct);
        }
        finally
        {
            ClearPostedPassword();
        }

        switch (result.Status)
        {
            case AccountDeletionStatus.Succeeded:
                await signInManager.SignOutAsync();
                TempData[AccountDeletedModel.SuccessFlagKey] = true;
                return RedirectToPage("/Account/AccountDeleted", new { area = "Identity" });

            case AccountDeletionStatus.NotFound:
                return await SignOutAndReturnToLoginAsync();

            case AccountDeletionStatus.ConfirmationRequired:
                ModelState.AddModelError(ConfirmationKey,
                    "Confirm that you understand the effects of deleting your account.");
                break;

            case AccountDeletionStatus.InvalidPassword:
                ModelState.AddModelError(PasswordKey, "The password is incorrect. Please try again.");
                break;

            case AccountDeletionStatus.Blocked:
                ModelState.AddModelError(string.Empty,
                    "Resolve the project responsibilities shown below, then recheck the requirements.");
                break;

            case AccountDeletionStatus.Conflict:
                ModelState.AddModelError(string.Empty,
                    "Your account or project responsibilities changed while we checked. Review the current requirements and try again.");
                break;

            case AccountDeletionStatus.Failed:
            default:
                ModelState.AddModelError(string.Empty,
                    "We could not complete your account deletion. Please try again.");
                break;
        }

        return await ReloadPageAsync(userId, ct);
    }

    private async Task<IActionResult> ReloadPageAsync(string userId, CancellationToken ct)
    {
        Eligibility = await accountDeletion.GetEligibilityAsync(userId, ct);
        return Eligibility.AccountExists ? Page() : await SignOutAndReturnToLoginAsync();
    }

    private void ClearPostedPassword()
    {
        Input.Password = null;
        ModelState.Remove(PasswordKey);
    }

    private async Task<IActionResult> SignOutAndReturnToLoginAsync()
    {
        await signInManager.SignOutAsync();
        return RedirectToPage("/Account/Login", new { area = "Identity" });
    }

    public sealed class InputModel
    {
        [DataType(DataType.Password), Display(Name = "Current password")]
        public string? Password { get; set; }

        [Display(Name = "Confirm account deletion")]
        public bool ConfirmDeletion { get; set; }
    }
}

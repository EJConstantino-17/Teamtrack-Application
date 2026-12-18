
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TeamTrack.Models;

namespace TeamTrack.Areas.Identity.Pages.Account;

[AllowAnonymous]
public class VerifyEmailModel(
    UserManager<ApplicationUser> userManager,
    IConfiguration configuration) : PageModel
{
    [BindProperty]
    public VerificationInput Input { get; set; } = new();

    [TempData]
    public string? VerificationEmail { get; set; }

    public void OnGet()
    {
        if (string.IsNullOrWhiteSpace(VerificationEmail))
        {
            ModelState.AddModelError(string.Empty,
                "Your verification session has expired. Please register again.");
            return;
        }

        TempData.Keep(nameof(VerificationEmail));
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var email = VerificationEmail;

        if (string.IsNullOrWhiteSpace(email))
        {
            ModelState.AddModelError(string.Empty,
                "Your verification session has expired. Please register again.");
            return Page();
        }

        TempData.Keep(nameof(VerificationEmail));

        if (!ModelState.IsValid)
            return Page();

        var user = await userManager.FindByEmailAsync(email);

        if (user is null || user.EmailConfirmed)
        {
            ModelState.AddModelError(string.Empty,
                "This verification request is invalid.");
            return Page();
        }

        if (user.EmailVerificationCodeExpiresAt is null ||
            user.EmailVerificationCodeExpiresAt <= DateTimeOffset.UtcNow ||
            string.IsNullOrWhiteSpace(user.EmailVerificationCodeHash))
        {
            ModelState.AddModelError(string.Empty,
                "Your verification code has expired.");
            return Page();
        }

        var secret = configuration["IdentityEmail:VerificationKey"];

        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException(
                "IdentityEmail:VerificationKey is not configured.");

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));

        var submittedHash = hmac.ComputeHash(
            Encoding.UTF8.GetBytes(Input.Code));

        var storedHash = Convert.FromBase64String(
            user.EmailVerificationCodeHash);

        if (!CryptographicOperations.FixedTimeEquals(submittedHash, storedHash))
        {
            ModelState.AddModelError("Input.Code",
                "The verification code is incorrect.");
            return Page();
        }

        // Confirm the user's email.
        user.EmailConfirmed = true;

        // Remove the used verification code.
        user.EmailVerificationCodeHash = null;
        user.EmailVerificationCodeExpiresAt = null;

        // Save all verification changes to the database.
        var updateResult = await userManager.UpdateAsync(user);

        if (!updateResult.Succeeded)
        {
            ModelState.AddModelError(string.Empty,
                "Unable to verify your email. Please try again.");
            return Page();
        }

        // Clear the completed verification session.
        VerificationEmail = null;
        TempData.Remove(nameof(VerificationEmail));

        TempData["RegistrationMessage"] =
            "Your email has been verified! You can now log in.";

        return RedirectToPage("./Login");
    }

    public sealed class VerificationInput
    {
        [Required]
        [RegularExpression(@"^\d{6}$",
            ErrorMessage = "Enter the 6-digit verification code.")]
        [Display(Name = "Verification code")]
        public string Code { get; set; } = string.Empty;
    }
}

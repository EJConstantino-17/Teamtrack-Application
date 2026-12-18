
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.UI.Services;
using TeamTrack.Models;

namespace TeamTrack.Areas.Identity.Pages.Account;

[AllowAnonymous]
public class RegisterModel(
    UserManager<ApplicationUser> userManager,
    IConfiguration configuration,
    IEmailSender emailSender) : PageModel
{
    [BindProperty]
    public RegistrationInput Input { get; set; } = new();

    public string? ReturnUrl { get; private set; }

    public void OnGet(string? returnUrl)
    {
        ReturnUrl = returnUrl;
    }

    public async Task<IActionResult> OnPostAsync(string? returnUrl)
    {
        ReturnUrl = returnUrl;

        if (!ModelState.IsValid)
            return Page();

        var fullName = Input.FullName.Trim();
        var email = Input.Email.Trim();

        var schoolDomains = configuration
            .GetSection("Registration:AllowedSchoolEmailDomains")
            .Get<string[]>() ?? [];

        var emailDomain = email[(email.LastIndexOf('@') + 1)..];

        if (schoolDomains.Length > 0 &&
            !schoolDomains.Contains(emailDomain, StringComparer.OrdinalIgnoreCase))
        {
            ModelState.AddModelError(
                "Input.Email",
                "Enter an email address from an approved school domain.");

            return Page();
        }

        var existingUser = await userManager.FindByEmailAsync(email);

        if (existingUser is not null)
        {
            ModelState.AddModelError(
                "Input.Email",
                "That email address is already registered.");

            return Page();
        }

        var user = new ApplicationUser
        {
            FullName = fullName,
            Email = email,
            UserName = email,
            EmailConfirmed = false
        };

        IdentityResult result;

        try
        {
            result = await userManager.CreateAsync(user, Input.Password);
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            ModelState.AddModelError(
                "Input.Email",
                "That email address is already registered.");

            return Page();
        }

        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
                ModelState.AddModelError(string.Empty, error.Description);

            return Page();
        }

        var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

        // Store an HMAC hash so the six-digit code cannot be
        // checked offline using a simple database lookup.
        var secret = configuration["IdentityEmail:VerificationKey"];

        if (string.IsNullOrWhiteSpace(secret))
        {
            await userManager.DeleteAsync(user);
            throw new InvalidOperationException(
                "Configure IdentityEmail:VerificationKey in User Secrets.");
        }

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));

        user.EmailVerificationCodeHash = Convert.ToBase64String(
            hmac.ComputeHash(Encoding.UTF8.GetBytes(code)));

        user.EmailVerificationCodeExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10);

        var updateResult = await userManager.UpdateAsync(user);

        if (!updateResult.Succeeded)
        {
            await userManager.DeleteAsync(user);
            ModelState.AddModelError(
                string.Empty,
                "Unable to prepare email verification. Please try again.");

            return Page();
        }

        try
        {
            await emailSender.SendEmailAsync(
                email,
                "TeamTrack Email Verification",
                $"<h2>Verify your TeamTrack account</h2>" +
                $"<p>Your verification code is:</p>" +
                $"<h1>{code}</h1>" +
                $"<p>This code expires in 10 minutes.</p>");
        }
        catch
        {
            await userManager.DeleteAsync(user);

            ModelState.AddModelError(
                string.Empty,
                "We couldn't send your verification email. Please try again.");

            return Page();
        }

        TempData["VerificationEmail"] = email;

        return RedirectToPage(
            "./VerifyEmail",
            new { returnUrl });
    }

    public sealed class RegistrationInput
    {
        [Required, StringLength(150), Display(Name = "Full name")]
        public string FullName { get; set; } = string.Empty;

        [Required, EmailAddress, StringLength(256), Display(Name = "School email")]
        public string Email { get; set; } = string.Empty;

        [Required, DataType(DataType.Password),
         StringLength(100, MinimumLength = 8)]
        public string Password { get; set; } = string.Empty;

        [Required, DataType(DataType.Password),
         Display(Name = "Confirm password"),
         Compare(nameof(Password))]
        public string ConfirmPassword { get; set; } = string.Empty;
    }
}

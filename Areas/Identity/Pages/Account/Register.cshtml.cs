using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Models;

namespace TeamTrack.Areas.Identity.Pages.Account;

[AllowAnonymous]
public class RegisterModel(UserManager<ApplicationUser> userManager, IConfiguration configuration) : PageModel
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
        {
            return Page();
        }

        var fullName = Input.FullName.Trim();
        var email = Input.Email.Trim();
        var schoolDomains = configuration.GetSection("Registration:AllowedSchoolEmailDomains").Get<string[]>()
            ?? [];
        var emailDomain = email[(email.LastIndexOf('@') + 1)..];

        if (schoolDomains.Length > 0 && !schoolDomains.Contains(emailDomain, StringComparer.OrdinalIgnoreCase))
        {
            ModelState.AddModelError("Input.Email", "Enter an email address from an approved school domain.");
            return Page();
        }

        var user = new ApplicationUser { FullName = fullName, Email = email, UserName = email };
        IdentityResult result;
        try
        {
            result = await userManager.CreateAsync(user, Input.Password);
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            if (await userManager.FindByEmailAsync(email) is null)
            {
                throw;
            }

            ModelState.AddModelError("Input.Email", "That email address is already registered.");
            return Page();
        }
        if (result.Succeeded)
        {
            TempData["RegistrationMessage"] = "Your account was created. You can now log in.";
            return RedirectToPage("./Login", new { returnUrl });
        }

        foreach (var error in result.Errors)
        {
            if (error.Code is "DuplicateEmail" or "DuplicateUserName")
            {
                ModelState.AddModelError("Input.Email", "That email address is already registered.");
                break;
            }
        }

        foreach (var error in result.Errors.Where(error => error.Code is not ("DuplicateEmail" or "DuplicateUserName")))
        {
            ModelState.AddModelError(string.Empty, error.Description);
        }

        return Page();
    }

    public sealed class RegistrationInput
    {
        [Required, StringLength(150), Display(Name = "Full name")]
        public string FullName { get; set; } = string.Empty;

        [Required, EmailAddress, StringLength(256), Display(Name = "School email")]
        public string Email { get; set; } = string.Empty;

        [Required, DataType(DataType.Password), StringLength(100, MinimumLength = 8)]
        public string Password { get; set; } = string.Empty;

        [Required, DataType(DataType.Password), Display(Name = "Confirm password"), Compare(nameof(Password))]
        public string ConfirmPassword { get; set; } = string.Empty;
    }
}

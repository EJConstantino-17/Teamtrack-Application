using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using TeamTrack.Models;

namespace TeamTrack.Areas.Identity.Pages.Account;

[AllowAnonymous]
public class ForgotPasswordModel(
    UserManager<ApplicationUser> userManager,
    IEmailSender emailSender,
    IWebHostEnvironment environment,
    IConfiguration configuration,
    ILogger<ForgotPasswordModel> logger) : PageModel
{
    [BindProperty, Required, EmailAddress, StringLength(256), Display(Name = "School email")]
    public string Email { get; set; } = string.Empty;

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var user = await userManager.FindByEmailAsync(Email.Trim());
        if (user?.Email is { } recipient)
        {
            var token = await userManager.GeneratePasswordResetTokenAsync(user);
            var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
            try
            {
                var resetUrl = GetResetUrl(code, user.Id);
                await emailSender.SendEmailAsync(recipient, "Reset your TeamTrack password",
                    $"<p><a href=\"{HtmlEncoder.Default.Encode(resetUrl)}\">Reset your password</a></p>");
            }
            catch (Exception exception) when (exception is System.Net.Mail.SmtpException
                or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
            {
                logger.LogError("Password reset email delivery failed ({ErrorType}).", exception.GetType().Name);
            }
        }

        return RedirectToPage("./ForgotPasswordConfirmation");
    }

    private string GetResetUrl(string code, string userId)
    {
    var resetPath = Url.Page("./ResetPassword", new { code, userId })
        ?? throw new InvalidOperationException("Could not generate the password reset path.");

        if (Uri.TryCreate(configuration["IdentityEmail:PublicBaseUrl"], UriKind.Absolute, out var origin)
            && origin.Scheme == Uri.UriSchemeHttps)
        {
            return new Uri(origin, resetPath).AbsoluteUri;
        }

        if (environment.IsDevelopment())
        {
            return $"{Request.Scheme}://{Request.Host}{resetPath}";
        }

        throw new InvalidOperationException("Configure IdentityEmail:PublicBaseUrl with the HTTPS application origin.");
    }
}

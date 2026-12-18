using System.Net;
using System.Net.Mail;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.Options;

namespace TeamTrack.Services;

public sealed class IdentityEmailSender(
    IOptions<IdentityEmailOptions> options,
    IWebHostEnvironment environment) : IEmailSender
{
    public async Task SendEmailAsync(string email, string subject, string htmlMessage)
    {
        var settings = options.Value;
        using var message = new MailMessage(settings.FromAddress, email, subject, htmlMessage)
        {
            IsBodyHtml = true
        };
        using var client = new SmtpClient();

        if (environment.IsDevelopment() && string.IsNullOrWhiteSpace(settings.Host))
        {
            var pickupDirectory = Path.GetFullPath(
                settings.DevelopmentPickupDirectory, environment.ContentRootPath);
            Directory.CreateDirectory(pickupDirectory);
            client.DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory;
            client.PickupDirectoryLocation = pickupDirectory;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(settings.Host))
            {
                throw new InvalidOperationException("Configure IdentityEmail:Host to send account emails.");
            }

            client.Host = settings.Host;
            client.Port = settings.Port;
            client.EnableSsl = true;

            if (!string.IsNullOrWhiteSpace(settings.UserName))
            {
                client.Credentials = new NetworkCredential(settings.UserName, settings.Password);
            }
        }

        await client.SendMailAsync(message);
    }
}

public sealed class IdentityEmailOptions
{
    public string FromAddress { get; set; } = "teamtrack@example.test";
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string DevelopmentPickupDirectory { get; set; } = "obj/identity-email";
}

using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;

namespace TeamTrack.Models;

public class ApplicationUser : IdentityUser
{
    [MaxLength(150)]
    public string FullName { get; set; } = string.Empty;
    [MaxLength(500)]
    public string? EmailVerificationCodeHash { get; set; }

    public DateTimeOffset? EmailVerificationCodeExpiresAt { get; set; }
}

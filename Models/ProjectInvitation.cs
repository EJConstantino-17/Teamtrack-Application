using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public class ProjectInvitation
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public int InvitedByMemberId { get; set; }
    public ProjectMember InvitedBy { get; set; } = null!;

    [MaxLength(256)]
    public string? RecipientEmail { get; set; }

    [MaxLength(64)]
    public required string TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public bool IncludeGroupMembership { get; set; }
    public int? AcceptedByMemberId { get; set; }
    public ProjectMember? AcceptedBy { get; set; }
}

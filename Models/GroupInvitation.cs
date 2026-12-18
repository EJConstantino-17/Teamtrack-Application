namespace TeamTrack.Models;

// Only outstanding invitations are stored. Joining a group never creates a ProjectMember.
public sealed class GroupInvitation
{
    public int Id { get; set; }
    public int InvitedById { get; set; }
    public GroupMember InvitedBy { get; set; } = null!;
    public required string RecipientId { get; set; }
    public ApplicationUser Recipient { get; set; } = null!;
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed record GroupInvitationPreview(int Id, string GroupName, string ManagerName, DateTimeOffset ExpiresAt);

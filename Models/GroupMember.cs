namespace TeamTrack.Models;

// A group roster controls future project membership. ProjectMember remains the
// authority for access, responsibilities, and history inside an existing project.
public class GroupMember
{
    public int Id { get; set; }
    public int GroupId { get; set; }
    public ProjectGroup Group { get; set; } = null!;
    public required string UserId { get; set; }
    public ApplicationUser User { get; set; } = null!;
    public bool IsManager { get; set; }
    public DateTimeOffset JoinedAt { get; set; }
    public DateTimeOffset? RemovedAt { get; set; }
}

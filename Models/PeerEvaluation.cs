namespace TeamTrack.Models;

public class PeerEvaluation
{
    public int ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public int OpenedByMemberId { get; set; }
    public ProjectMember OpenedBy { get; set; } = null!;
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

namespace TeamTrack.Models;

public class TaskAssignment
{
    public int ProjectId { get; set; }
    public int ProjectTaskId { get; set; }
    public ProjectTask Task { get; set; } = null!;
    public int ProjectMemberId { get; set; }
    public ProjectMember Member { get; set; } = null!;
    public DateTimeOffset AssignedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? UnassignedAt { get; set; }
}

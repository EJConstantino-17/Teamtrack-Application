using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public class ProjectActivity
{
    public long Id { get; set; }
    public int ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public int ActorMemberId { get; set; }
    public ProjectMember Actor { get; set; } = null!;

    [MaxLength(60)]
    public required string EventType { get; set; }

    [MaxLength(2000)]
    public required string Description { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

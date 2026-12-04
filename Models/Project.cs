using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public class Project
{
    public int Id { get; set; }
    public int ProjectGroupId { get; set; }
    public ProjectGroup Group { get; set; } = null!;

    [MaxLength(150)]
    public required string Title { get; set; }

    [MaxLength(2000)]
    public required string Description { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly TargetEndDate { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

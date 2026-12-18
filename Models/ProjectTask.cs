using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public enum ProjectTaskStatus
{
    NotStarted,
    InProgress,
    ForReview,
    Done
}

public class ProjectTask
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    [MaxLength(150)]
    public required string Title { get; set; }

    [MaxLength(2000)]
    public string? Description { get; set; }

    [MaxLength(30)]
    public string? Priority { get; set; }
    public DateTimeOffset Deadline { get; set; }
    public ProjectTaskStatus Status { get; set; }

    [MaxLength(1000)]
    public string? RevisionNotes { get; set; }
    public DateTimeOffset? ReturnedForRevisionAt { get; set; }

    public DateTimeOffset? ApprovedAt { get; set; }
    public int? ApprovedByMemberId { get; set; }
    public ProjectMember? ApprovedBy { get; set; }
}

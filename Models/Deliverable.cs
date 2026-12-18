using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public class Deliverable
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project Project { get; set; } = null!;
    public int? ProjectTaskId { get; set; }
    public ProjectTask? Task { get; set; }
    public int SubmittedByMemberId { get; set; }
    public ProjectMember SubmittedBy { get; set; } = null!;
    public DateTimeOffset SubmittedAt { get; set; }
    public DateTimeOffset? DeadlineAtSubmission { get; set; }

    [MaxLength(2048)]
    public string? LinkUrl { get; set; }

    [MaxLength(512)]
    public string? StorageKey { get; set; }

    [MaxLength(255)]
    public string? OriginalFileName { get; set; }

    [MaxLength(1000)]
    public string? Notes { get; set; }
}

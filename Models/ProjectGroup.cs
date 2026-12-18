using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public class ProjectGroup
{
    public int Id { get; set; }

    [MaxLength(150)]
    public required string Name { get; set; }
    [MaxLength(150)]
    public string NormalizedName { get; set; } = string.Empty;
    public bool HasLegacyNameConflict { get; set; }
    public bool RosterConfirmed { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public required string CreatedById { get; set; }
    public ApplicationUser CreatedBy { get; set; } = null!;
}

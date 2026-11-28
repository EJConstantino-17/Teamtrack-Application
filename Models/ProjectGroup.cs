using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public class ProjectGroup
{
    public int Id { get; set; }

    [MaxLength(150)]
    public required string Name { get; set; }
    public required string CreatedById { get; set; }
    public ApplicationUser CreatedBy { get; set; } = null!;
}

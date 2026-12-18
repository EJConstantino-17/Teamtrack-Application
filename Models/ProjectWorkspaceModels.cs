using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public sealed class CreateProjectInput : IValidatableObject
{
    public int? GroupId { get; set; }

    [StringLength(150), Display(Name = "Group name")]
    public string? GroupName { get; set; }

    [Required, StringLength(150)]
    public string Title { get; set; } = string.Empty;

    [Required, StringLength(2000)]
    public string Description { get; set; } = string.Empty;

    [Required, Display(Name = "Start date")]
    public DateOnly? StartDate { get; set; }

    [Required, Display(Name = "Target end date")]
    public DateOnly? TargetEndDate { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (GroupId is null && string.IsNullOrWhiteSpace(GroupName))
        {
            yield return new ValidationResult("Enter a name for the new group.", [nameof(GroupName)]);
        }

        if (StartDate is not null && TargetEndDate < StartDate)
        {
            yield return new ValidationResult("The target end date must be on or after the start date.",
                [nameof(TargetEndDate)]);
        }
    }
}

public record ProjectWorkspace(
    Project Project,
    IReadOnlyList<ProjectMemberListItem> Members,
    bool IsLeader,
    int MemberLimit)
{
    public bool IsReadOnly => Project.CompletedAt.HasValue || Project.ArchivedAt.HasValue;
}

public record ProjectMemberListItem(int Id, string Name, bool IsLeader);

public record ProjectInvitationPreview(
    string ProjectTitle,
    string GroupName,
    string Description,
    DateOnly StartDate,
    DateOnly TargetEndDate,
    string InvitedByName,
    DateTimeOffset? ExpiresAt,
    bool CanAccept,
    bool CanReject,
    string? UnavailableReason,
    bool ExpiresAtProjectDeadline = false);

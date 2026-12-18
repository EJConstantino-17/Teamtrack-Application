using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public sealed class CreateProjectInput : IValidatableObject
{
    [Required(ErrorMessage = "Choose an existing group first."), Range(1, int.MaxValue)]
    public int? GroupId { get; set; }

    [Required, StringLength(150)]
    public string Title { get; set; } = string.Empty;

    [Required, StringLength(2000)]
    public string Description { get; set; } = string.Empty;

    [Required, Display(Name = "Start date")]
    public DateOnly? StartDate { get; set; }

    [Required, Display(Name = "Target end date")]
    public DateOnly? TargetEndDate { get; set; }

    public static DateOnly Today => DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).Date);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var today = Today;
        if (StartDate < today)
            yield return new ValidationResult("Choose today or a future start date.", [nameof(StartDate)]);
        if (TargetEndDate < today)
            yield return new ValidationResult("Choose today or a future target end date.", [nameof(TargetEndDate)]);
        else if (StartDate is not null && TargetEndDate < StartDate)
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
    public bool CanViewGroup { get; init; }
    public bool CanCreateInGroup { get; init; }
    public bool CanAddGroupMembers { get; init; }
    public bool EvaluationOpen { get; init; }
    public bool EvaluationClosed { get; init; }
    public bool CanComplete => IsLeader && !IsReadOnly && !EvaluationOpen && (EvaluationClosed || Members.Count == 1);
    public IReadOnlyList<GroupMemberDisplay> AvailableMembers { get; init; } = [];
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
    bool ExpiresAtProjectDeadline = false,
    bool IncludeGroupMembership = false);

using System.ComponentModel.DataAnnotations;
using TeamTrack.Services;

namespace TeamTrack.Models;

public sealed class CreateGroupInput : IValidatableObject
{
    [Display(Name = "Group name")]
    public string? GroupName { get; set; }

    public bool ConfirmSeparateGroup { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (GroupNameRules.Validate(GroupName) is string error)
        {
            yield return new ValidationResult(error, [nameof(GroupName)]);
        }
    }
}

public static class GroupLimits
{
    public const int MemberLimit = 12;
}

public sealed record GroupMemberDisplay(string UserId, string Name, bool IsManager, DateTimeOffset JoinedAt);

public sealed record GroupChoice(
    int Id,
    string Name,
    string CreatorName,
    bool IsCreator,
    bool IsManager,
    bool IsArchived,
    bool NeedsRosterReview,
    bool HasLegacyNameConflict,
    IReadOnlyList<GroupMemberDisplay> Members)
{
    public int MemberCount => Members.Count;
    public bool HasActiveProjects { get; init; }
    public bool CanArchive => IsManager && !IsArchived && !HasActiveProjects;
    public bool CanCreate => IsManager && !IsArchived && !NeedsRosterReview
        && MemberCount is > 0 and <= GroupLimits.MemberLimit;
    public string DisplayName => $"{Name} · Group #{Id} · {(IsCreator ? "Created" : "Joined")}"
        + (IsArchived ? " · Archived" : NeedsRosterReview ? " · Review roster" : string.Empty);
}

public sealed record GroupProjectLink(int Id, string Title, bool IsLeader);
public sealed record FormerGroup(int Id, string Name, DateTimeOffset RemovedAt);

public sealed record GroupDetailsViewModel(
    GroupChoice Group,
    string ViewerUserId,
    IReadOnlyList<GroupProjectLink> Projects);

public enum GroupStatus
{
    Success,
    NotFound,
    Forbidden,
    Archived,
    NeedsRosterReview,
    DuplicateName,
    ConfirmSeparateGroup,
    InvalidInput,
    Full,
    TransferRequired,
    ActiveProjects,
    Conflict
}

public sealed record GroupOperationResult(
    GroupStatus Status,
    string? Message = null,
    int? GroupId = null,
    int? ProjectId = null,
    int? ExistingGroupId = null)
{
    public bool Succeeded => Status == GroupStatus.Success;
}

// The roster is intentionally absent for project-only participants. They can
// still reach the individual projects they belong to, not sibling projects.
public sealed record TrackProject(int Id, string Title, bool IsLeader, bool IsCompleted,
    bool IsArchived, DateOnly TargetEndDate)
{
    public string Status => IsArchived ? "Archived" : IsCompleted ? "Completed" : "Active";
}

public sealed record TrackGroup(int Id, string Name, bool IsArchived, GroupChoice? Roster,
    IReadOnlyList<TrackProject> Projects)
{
    public bool CanCreateProject => Roster?.CanCreate == true;
    public string Role => Roster is null ? "Project access only" : Roster.IsManager ? "Group leader"
        : Roster.NeedsRosterReview ? "Roster candidate" : "Group member";
}

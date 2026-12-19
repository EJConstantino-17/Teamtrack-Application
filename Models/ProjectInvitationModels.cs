namespace TeamTrack.Models;

public sealed class MyProjectsViewModel
{
    public IReadOnlyList<TrackGroup> Groups { get; init; } = [];
    public IReadOnlyList<FormerGroup> FormerGroups { get; init; } = [];
    public IReadOnlyList<GroupInvitationPreview> GroupInvitations { get; init; } = [];
    public int? ExpandedGroupId { get; init; }
}

public sealed record InvitationReviewState(bool CanAccept, bool CanReject, string? UnavailableReason);

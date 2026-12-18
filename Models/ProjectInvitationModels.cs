using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public sealed class MyProjectsViewModel
{
    public IReadOnlyList<TrackGroup> Groups { get; init; } = [];
    public int? ExpandedGroupId { get; init; }

    [StringLength(2048), Display(Name = "Invitation code or link")]
    public string? InvitationCode { get; init; }
}

public sealed record InvitationReviewState(bool CanAccept, bool CanReject, string? UnavailableReason);

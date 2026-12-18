using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public sealed class SubmitPeerEvaluationInput
{
    public List<PeerRatingInput> Ratings { get; set; } = [];
}

public sealed class PeerRatingInput
{
    public int MemberId { get; set; }

    [Range(1, 5), Display(Name = "Quality of work")]
    public int QualityOfWork { get; set; }

    [Range(1, 5), Display(Name = "Reliability and meeting deadlines")]
    public int Reliability { get; set; }

    [Range(1, 5), Display(Name = "Communication and teamwork")]
    public int Teamwork { get; set; }

    [Range(1, 5), Display(Name = "Effort and participation")]
    public int Participation { get; set; }

    [StringLength(1000)]
    public string? Comment { get; set; }
}

public record PeerEvaluationWorkspace(
    int ProjectId, string ProjectTitle, bool CanOpen, bool CanManage, bool IsOpen, bool HasSubmitted,
    bool HasStarted, int MemberCount, int SubmittedCount, IReadOnlyList<PeerRatingTarget> Targets,
    IReadOnlyList<PeerEvaluationAverage> Averages, int MinimumRatings, IReadOnlyList<string> ReceivedComments)
{
    public bool CanClose => CanManage && IsOpen && SubmittedCount == MemberCount;
}

public record PeerRatingTarget(int MemberId, string Name, PeerRatingInput? Saved = null);

public record PeerEvaluationAverage(string Name, decimal QualityOfWork, decimal Reliability,
    decimal Teamwork, decimal Participation)
{
    public decimal Overall => (QualityOfWork + Reliability + Teamwork + Participation) / 4m;
}

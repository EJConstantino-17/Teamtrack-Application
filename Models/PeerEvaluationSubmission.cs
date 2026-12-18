namespace TeamTrack.Models;

public class PeerEvaluationSubmission
{
    public int ProjectId { get; set; }
    public PeerEvaluation Evaluation { get; set; } = null!;
    public int RaterMemberId { get; set; }
    public ProjectMember Rater { get; set; } = null!;
    public DateTimeOffset SubmittedAt { get; set; }
}

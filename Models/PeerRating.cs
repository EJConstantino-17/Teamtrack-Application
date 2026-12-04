using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public class PeerRating
{
    public int ProjectId { get; set; }
    public int RaterMemberId { get; set; }
    public PeerEvaluationSubmission Submission { get; set; } = null!;
    public int RatedMemberId { get; set; }
    public ProjectMember RatedMember { get; set; } = null!;
    public byte QualityOfWork { get; set; }
    public byte Reliability { get; set; }
    public byte Teamwork { get; set; }
    public byte Participation { get; set; }

    [MaxLength(1000)]
    public string? Comment { get; set; }
}

using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public sealed class SubmitDeliverableInput : IValidatableObject
{
    public const int MaxFileBytes = 10 * 1024 * 1024;

    [Display(Name = "Task (optional)")]
    public int? TaskId { get; set; }

    [Display(Name = "File")]
    public IFormFile? File { get; set; }

    [StringLength(2048), Display(Name = "Deliverable link")]
    public string? LinkUrl { get; set; }

    [StringLength(1000)]
    public string? Notes { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if ((File is null) == string.IsNullOrWhiteSpace(LinkUrl))
        {
            yield return new ValidationResult("Provide either a file or a link.", [nameof(File), nameof(LinkUrl)]);
        }

        if (File is not null && (File.Length <= 0 || File.Length > MaxFileBytes))
        {
            yield return new ValidationResult("The file must be between 1 byte and 10 MB.", [nameof(File)]);
        }

        if (!string.IsNullOrWhiteSpace(LinkUrl)
            && (!Uri.TryCreate(LinkUrl.Trim(), UriKind.Absolute, out var link)
                || link.Scheme is not ("https" or "http") || string.IsNullOrEmpty(link.Host)
                || !string.IsNullOrEmpty(link.UserInfo)))
        {
            yield return new ValidationResult("Enter a valid HTTP or HTTPS link.", [nameof(LinkUrl)]);
        }
    }
}

public record ContributionWorkspace(int ProjectId, string ProjectTitle, bool IsReadOnly,
    IReadOnlyList<MemberContribution> Members);

public record MemberContribution(string Name, bool IsRemoved,
    IReadOnlyList<ContributionTask> Tasks, IReadOnlyList<ContributionSubmission> Submissions)
{
    public int CompletedCount => Tasks.Count(task => task.CompletedAt.HasValue);
    public int OnTimeCount => Submissions.Count(item => item.IsLate == false);
    public int LateCount => Submissions.Count(item => item.IsLate == true);
}

public record ContributionTask(string Title, DateTimeOffset AssignedAt, DateTimeOffset? CompletedAt);

public record ContributionSubmission(int Id, string? TaskTitle, string? FileName, string? LinkUrl,
    string? Notes, DateTimeOffset SubmittedAt, DateTimeOffset? Deadline)
{
    public bool? IsLate => Deadline is DateTimeOffset deadline ? SubmittedAt > deadline : null;
}

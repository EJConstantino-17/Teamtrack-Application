using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public sealed class EditTaskInput
{
    [Required, StringLength(150)]
    public string Title { get; set; } = string.Empty;

    [StringLength(2000)]
    public string? Description { get; set; }

    [StringLength(30)]
    public string? Priority { get; set; }

    [Required, Display(Name = "Deadline (Philippine time)")]
    public DateTime? Deadline { get; set; }

    [MinLength(1, ErrorMessage = "Select at least one assignee."), Display(Name = "Assignees")]
    public int[] AssigneeIds { get; set; } = [];
}

public record TaskListItem(
    int Id, string Title, string? Description, string? Priority, DateTimeOffset Deadline,
    ProjectTaskStatus Status, IReadOnlyList<string> Assignees, bool AssignedToMe)
{
    public IReadOnlyList<TaskDeliverableItem> Deliverables { get; init; } = [];
    public bool HasSubmittedWork { get; init; }
    public string? RevisionNotes { get; init; }
    public DateTimeOffset? ReturnedForRevisionAt { get; init; }

    public string StatusLabel => Status switch
    {
        ProjectTaskStatus.NotStarted => "Not started",
        ProjectTaskStatus.InProgress => "In progress",
        ProjectTaskStatus.ForReview => "For review",
        _ => "Done"
    };
}

public record TaskWorkspace(
    int ProjectId, string ProjectTitle, bool IsLeader, bool IsReadOnly,
    DateTimeOffset Now, IReadOnlyList<TaskListItem> Tasks)
{
    public int? ExpandedTaskId { get; init; }
    public SubmitDeliverableInput? DeliverableInput { get; init; }
}

public record TaskDeliverableItem(
    int Id, string SubmittedByName, bool IsMine, string? FileName, string? LinkUrl,
    string? Notes, DateTimeOffset SubmittedAt, DateTimeOffset? Deadline)
{
    public bool? IsLate => Deadline is DateTimeOffset deadline ? SubmittedAt > deadline : null;
}

public record TaskWorkflowConfirmation(
    int ProjectId, int TaskId, string TaskTitle, bool IsRevision,
    [StringLength(1000, ErrorMessage = "Revision notes must be 1,000 characters or fewer.")] string? RevisionNotes);

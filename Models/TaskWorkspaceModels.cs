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
    DateTimeOffset Now, IReadOnlyList<TaskListItem> Tasks);

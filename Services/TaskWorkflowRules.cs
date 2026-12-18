using TeamTrack.Models;

namespace TeamTrack.Services;

/// <summary>Shared state-transition and review-feedback rules for the task workspace.</summary>
public static class TaskWorkflowRules
{
    public const int MaxRevisionNotesLength = 1000;

    public static bool CanChangeStatus(
        ProjectTaskStatus current, ProjectTaskStatus requested, bool hasSubmittedWork) =>
        (current is ProjectTaskStatus.NotStarted or ProjectTaskStatus.InProgress)
        && (requested is ProjectTaskStatus.NotStarted or ProjectTaskStatus.InProgress or ProjectTaskStatus.ForReview)
        && !(requested == ProjectTaskStatus.NotStarted && hasSubmittedWork);

    // Validate the original input before trimming. A long whitespace-padded value
    // must not evade the same length limit applied by the HTTP form and database.
    public static bool AreRevisionNotesValid(string? notes) =>
        notes is null || notes.Length <= MaxRevisionNotesLength;

    public static string? NormalizeRevisionNotes(string? notes) =>
        string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
}

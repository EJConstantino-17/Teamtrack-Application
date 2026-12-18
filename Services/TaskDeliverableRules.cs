using System.ComponentModel.DataAnnotations;
using TeamTrack.Models;

namespace TeamTrack.Services;

/// <summary>Shared validation for new task submissions. Historical project-level records remain readable.</summary>
public static class TaskDeliverableRules
{
    public static bool CanSubmit(ProjectTaskStatus status) =>
        status is ProjectTaskStatus.NotStarted or ProjectTaskStatus.InProgress;

    public static IReadOnlyList<ValidationResult> ValidateInput(SubmitDeliverableInput input)
    {
        var errors = new List<ValidationResult>();
        Validator.TryValidateObject(input, new ValidationContext(input), errors, validateAllProperties: true);
        return errors;
    }
}

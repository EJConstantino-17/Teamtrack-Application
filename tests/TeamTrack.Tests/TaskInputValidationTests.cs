using System.ComponentModel.DataAnnotations;
using TeamTrack.Models;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class TaskInputValidationTests
{
    [Test]
    public void Validate_WithValidTaskInput_ReturnsNoErrors()
    {
        // Arrange
        var input = CreateValidInput();

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Validate_WhenNoAssigneeIsSelected_ReturnsAssigneeError()
    {
        // Arrange
        var input = CreateValidInput();
        input.AssigneeIds = Array.Empty<int>();

        // Act
        var errors = Validate(input);
        var invalidMembers = errors.SelectMany(error => error.MemberNames).ToArray();

        // Assert
        Assert.That(invalidMembers, Does.Contain(nameof(EditTaskInput.AssigneeIds)));
    }

    [Test]
    public void Validate_WhenDeadlineIsMissing_ReturnsDeadlineError()
    {
        // Arrange
        var input = CreateValidInput();
        input.Deadline = null;

        // Act
        var errors = Validate(input);
        var invalidMembers = errors.SelectMany(error => error.MemberNames).ToArray();

        // Assert
        Assert.That(invalidMembers, Does.Contain(nameof(EditTaskInput.Deadline)));
    }

    [TestCase(150, true)]
    [TestCase(151, false)]
    public void Validate_TitleLengthBoundary_ReturnsExpectedResult(int length, bool expectedValid)
    {
        // Arrange
        var input = CreateValidInput();
        input.Title = new string('T', length);

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    [TestCase(2000, true)]
    [TestCase(2001, false)]
    public void Validate_DescriptionLengthBoundary_ReturnsExpectedResult(int length, bool expectedValid)
    {
        // Arrange
        var input = CreateValidInput();
        input.Description = new string('D', length);

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    private static EditTaskInput CreateValidInput() => new()
    {
        Title = "Implement landing page",
        Description = "Create and verify a unified TeamTrack landing page.",
        Priority = "High",
        Deadline = new DateTime(2026, 12, 20, 17, 0, 0),
        AssigneeIds = new[] { 1 }
    };

    private static List<ValidationResult> Validate(EditTaskInput input)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(input, new ValidationContext(input), results, validateAllProperties: true);
        return results;
    }
}

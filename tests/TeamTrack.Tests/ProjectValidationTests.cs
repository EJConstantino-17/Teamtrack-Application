using System.ComponentModel.DataAnnotations;
using TeamTrack.Models;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class ProjectValidationTests
{
    [Test]
    public void Validate_NewGroupWithoutAName_ReturnsValidationError()
    {
        // Arrange
        var input = CreateValidInput();
        input.GroupId = null;
        input.GroupName = "   ";

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Any(error => error.ErrorMessage == "Enter a name for the new group."), Is.True);
    }

    [Test]
    public void Validate_ExistingGroupWithoutAGroupName_IsValid()
    {
        // Arrange
        var input = CreateValidInput();
        input.GroupId = 7;
        input.GroupName = null;

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Validate_TargetDateBeforeStartDate_ReturnsValidationError()
    {
        // Arrange
        var input = CreateValidInput();
        input.StartDate = new DateOnly(2026, 12, 10);
        input.TargetEndDate = new DateOnly(2026, 12, 9);

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Any(error =>
            error.ErrorMessage == "The target end date must be on or after the start date."), Is.True);
    }

    [TestCase(10, 10, true)]
    [TestCase(10, 11, true)]
    [TestCase(10, 9, false)]
    public void Validate_ProjectDateBoundaries_ReturnExpectedResult(
        int startDay,
        int endDay,
        bool expectedValid)
    {
        // Arrange
        var input = CreateValidInput();
        input.StartDate = new DateOnly(2026, 12, startDay);
        input.TargetEndDate = new DateOnly(2026, 12, endDay);

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    [Test]
    public void Validate_WhenRequiredFieldsAreMissing_ReturnsErrorsForEachField()
    {
        // Arrange
        var input = new CreateProjectInput
        {
            GroupId = 1,
            Title = string.Empty,
            Description = string.Empty,
            StartDate = null,
            TargetEndDate = null
        };

        // Act
        var errors = Validate(input);
        var members = errors.SelectMany(error => error.MemberNames).ToHashSet();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(members, Does.Contain(nameof(CreateProjectInput.Title)));
            Assert.That(members, Does.Contain(nameof(CreateProjectInput.Description)));
            Assert.That(members, Does.Contain(nameof(CreateProjectInput.StartDate)));
            Assert.That(members, Does.Contain(nameof(CreateProjectInput.TargetEndDate)));
        });
    }

    [Test]
    public void IsReadOnly_ForActiveProject_ReturnsFalse()
    {
        // Arrange
        var project = CreateProject();
        var workspace = new ProjectWorkspace(
            project,
            Array.Empty<ProjectMemberListItem>(),
            IsLeader: true,
            MemberLimit: 12);

        // Act
        var result = workspace.IsReadOnly;

        // Assert
        Assert.That(result, Is.False);
    }

    [Test]
    public void IsReadOnly_ForCompletedProject_ReturnsTrue()
    {
        // Arrange
        var project = CreateProject();
        project.CompletedAt = DateTimeOffset.UtcNow;
        var workspace = new ProjectWorkspace(
            project,
            Array.Empty<ProjectMemberListItem>(),
            IsLeader: true,
            MemberLimit: 12);

        // Act
        var result = workspace.IsReadOnly;

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public void IsReadOnly_ForArchivedProject_ReturnsTrue()
    {
        // Arrange
        var project = CreateProject();
        project.ArchivedAt = DateTimeOffset.UtcNow;
        var workspace = new ProjectWorkspace(
            project,
            Array.Empty<ProjectMemberListItem>(),
            IsLeader: true,
            MemberLimit: 12);

        // Act
        var result = workspace.IsReadOnly;

        // Assert
        Assert.That(result, Is.True);
    }

    private static CreateProjectInput CreateValidInput() => new()
    {
        GroupName = "Trailblazers",
        Title = "TeamTrack",
        Description = "Group accountability and peer evaluation system.",
        StartDate = new DateOnly(2026, 12, 1),
        TargetEndDate = new DateOnly(2026, 12, 17)
    };

    private static Project CreateProject() => new()
    {
        Title = "TeamTrack",
        Description = "Group accountability and peer evaluation system.",
        StartDate = new DateOnly(2026, 12, 1),
        TargetEndDate = new DateOnly(2026, 12, 17)
    };

    private static List<ValidationResult> Validate(CreateProjectInput input)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(input, new ValidationContext(input), results, validateAllProperties: true);
        return results;
    }
}

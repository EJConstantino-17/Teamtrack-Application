using System.ComponentModel.DataAnnotations;
using TeamTrack.Models;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class GroupModelTests
{
    private static readonly DateTimeOffset JoinedAt =
        new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [TestCase(false, false, 0, false)]
    [TestCase(false, false, 1, true)]
    [TestCase(false, false, 12, true)]
    [TestCase(false, false, 13, false)]
    [TestCase(true, false, 2, false)]
    [TestCase(false, true, 2, false)]
    [TestCase(true, true, 2, false)]
    public void GroupChoice_CanCreate_RequiresAConfirmedActiveRosterWithinCapacity(
        bool archived, bool needsReview, int memberCount, bool expected)
    {
        // Arrange: a current group leader must also satisfy all roster and status requirements.
        var members = Enumerable.Range(1, memberCount)
            .Select(index => new GroupMemberDisplay($"user-{index}", $"Member {index}", index == 1, JoinedAt))
            .ToArray();
        var choice = new GroupChoice(7, "Shared team", "Original creator", false, true,
            archived, needsReview, false, members);

        // Act
        var canCreate = choice.CanCreate;

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(canCreate, Is.EqualTo(expected));
            Assert.That(choice.MemberCount, Is.EqualTo(memberCount));
        });
    }

    [Test]
    public void GroupChoice_DisplayName_DistinguishesUnrelatedGroupsWithTheSameName()
    {
        // Arrange
        var first = new GroupChoice(7, "Research team", "First creator", false, false,
            false, false, false, []);
        var second = first with { Id = 19, CreatorName = "Second creator" };

        // Act
        var firstLabel = first.DisplayName;
        var secondLabel = second.DisplayName;

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(firstLabel, Does.Contain("Research team"));
            Assert.That(secondLabel, Does.Contain("Research team"));
            Assert.That(firstLabel, Is.Not.EqualTo(secondLabel));
        });
    }

    [Test]
    public void GroupChoice_OrdinaryGroupMemberCannotCreateProject()
    {
        // Arrange
        var group = new GroupChoice(7, "Research", "Leader", false, false,
            false, false, false, [new("viewer", "Viewer", false, JoinedAt)]);
        // Act
        var allowed = group.CanCreate;
        // Assert
        Assert.That(allowed, Is.False);
    }

    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    public void GroupChoice_CanArchive_RequiresNoActiveProjects(bool archived, bool activeProjects, bool expected)
    {
        // Arrange
        var group = new GroupChoice(7, "Research", "Leader", true, true,
            archived, false, false, [new("leader", "Leader", true, JoinedAt)]) { HasActiveProjects = activeProjects };
        // Act
        var result = group.CanArchive;
        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase(0)]
    [TestCase(-1)]
    public void CreateProjectInput_RequiresPositiveExistingGroupId(int? groupId)
    {
        // Arrange
        var input = ValidInput();
        input.GroupId = groupId;
        // Act
        var errors = Validate(input);
        // Assert
        Assert.That(errors.Any(error => error.MemberNames.Contains(nameof(CreateProjectInput.GroupId))), Is.True);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \t\u2003 ")]
    public void CreateGroupInput_ReportsTheMissingName(string? name)
    {
        // Arrange
        var input = new CreateGroupInput { GroupName = name };
        // Act
        var errors = Validate(input);
        // Assert
        Assert.That(errors.Any(error => error.MemberNames.Contains(nameof(CreateGroupInput.GroupName))), Is.True);
    }

    [Test]
    public void CreateGroupInput_AcceptsANameWhoseNormalizedLengthIs150()
    {
        // Arrange
        var input = new CreateGroupInput { GroupName = " \t" + new string('x', 150) + "\u2003 " };
        // Act
        var errors = Validate(input);
        // Assert
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void CreateGroupInput_RejectsANameLongerThan150()
    {
        // Arrange
        var input = new CreateGroupInput { GroupName = new string('x', 151) };
        // Act
        var errors = Validate(input);
        // Assert
        Assert.That(errors.Any(error => error.MemberNames.Contains(nameof(CreateGroupInput.GroupName))), Is.True);
    }

    [Test]
    public void CreateProjectInput_ExistingGroup_StillValidatesTheProjectDates()
    {
        // Arrange
        var input = ValidInput();
        input.TargetEndDate = input.StartDate!.Value.AddDays(-1);
        // Act
        var errors = Validate(input);
        // Assert
        Assert.That(errors.Any(error => error.MemberNames.Contains(nameof(CreateProjectInput.TargetEndDate))), Is.True);
    }

    [Test]
    public void TrackGroup_ProjectOnlyAccess_DoesNotExposeGroupActions()
    {
        // Arrange
        var track = new TrackGroup(1, "Research", false, null,
            [new(4, "Project", true, false, false, new DateOnly(2026, 12, 20))]);
        // Act
        var canCreate = track.CanCreateProject;
        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(canCreate, Is.False);
            Assert.That(track.Role, Is.EqualTo("Project access only"));
            Assert.That(track.Roster, Is.Null);
        });
    }

    [Test]
    public void ProjectWorkspace_WithoutExplicitGroupAuthorization_DoesNotExposeGroupActions()
    {
        // Arrange
        var project = new Project { Title = "Project", Description = "Existing project." };
        var workspace = new ProjectWorkspace(project, [], IsLeader: true, MemberLimit: 12);

        // Act
        var permissions = new[] { workspace.CanViewGroup, workspace.CanCreateInGroup, workspace.CanInviteToGroup };

        // Assert
        Assert.That(permissions, Is.All.EqualTo(false),
            "Project leadership alone must not grant group access or group-invitation authority.");
    }

    [Test]
    public void InvitationModels_OmittedNewFlag_RetainProjectOnlyScope()
    {
        // Arrange: older call sites omit the new optional preview argument and entity property.
        var invitation = new ProjectInvitation { TokenHash = new string('a', 64) };
        var preview = new ProjectInvitationPreview("Project", "Group", "Description",
            new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "Leader",
            JoinedAt.AddDays(7), true, true, null);

        // Act
        var scopes = new[] { invitation.IncludeGroupMembership, preview.IncludeGroupMembership };

        // Assert
        Assert.That(scopes, Is.All.EqualTo(false));
    }

    private static CreateProjectInput ValidInput() => new()
    {
        GroupId = 7,
        Title = "New project",
        Description = "A project with valid details.",
        StartDate = new DateOnly(2026, 12, 1),
        TargetEndDate = new DateOnly(2026, 12, 31)
    };

    private static IReadOnlyList<ValidationResult> Validate(object input)
    {
        var errors = new List<ValidationResult>();
        Validator.TryValidateObject(input, new ValidationContext(input), errors, validateAllProperties: true);
        return errors;
    }
}

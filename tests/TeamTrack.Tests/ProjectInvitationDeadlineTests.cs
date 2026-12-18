using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class ProjectInvitationDeadlineTests
{
    private static readonly TimeSpan PhilippineOffset = TimeSpan.FromHours(8);
    private static readonly DateOnly TargetDate = new(2026, 12, 20);
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 12, 18, 2, 46, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ProjectDeadline =
        new(2026, 12, 20, 16, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LegacyExpiry =
        new(2026, 12, 25, 2, 46, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MaximumProjectDeadline =
        new DateTimeOffset(9999, 12, 31, 15, 59, 59, TimeSpan.Zero).AddTicks(9_999_999);

    [TestCase(2026, 12, 20)]
    [TestCase(2026, 12, 31)]
    [TestCase(2024, 2, 29)]
    public void GetProjectDeadline_IncludesTheEntirePhilippineTargetDayAndReturnsUtc(
        int year,
        int month,
        int day)
    {
        // Arrange
        var targetDate = new DateOnly(year, month, day);
        var expected = new DateTimeOffset(year, month, day, 16, 0, 0, TimeSpan.Zero);

        // Act
        var deadline = ProjectInvitationRules.GetProjectDeadline(targetDate);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(deadline, Is.EqualTo(expected));
            Assert.That(deadline.Offset, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [Test]
    public void GetProjectDeadline_MaximumDate_UsesTheLastRepresentablePhilippineTick()
    {
        // Arrange
        var targetDate = DateOnly.MaxValue;

        // Act
        var deadline = ProjectInvitationRules.GetProjectDeadline(targetDate);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(deadline, Is.EqualTo(MaximumProjectDeadline));
            Assert.That(deadline.Offset, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [Test]
    public void GetNewInvitationExpiry_December18InviteForDecember20Project_ExpiresAtProjectDeadline()
    {
        // Arrange
        var targetDate = TargetDate;
        var now = CreatedAt;

        // Act
        var expiry = ProjectInvitationRules.GetNewInvitationExpiry(targetDate, now);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(expiry, Is.EqualTo(ProjectDeadline));
            Assert.That(expiry?.Offset, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [TestCase(-7)]
    [TestCase(0)]
    [TestCase(8)]
    public void GetNewInvitationExpiry_DistantProjectDeadline_PreservesSevenDaysAtEveryOffset(
        int offsetHours)
    {
        // Arrange
        var targetDate = new DateOnly(2026, 12, 31);
        var instant = new DateTimeOffset(2026, 12, 18, 20, 46, 0, TimeSpan.Zero);
        var now = instant.ToOffset(TimeSpan.FromHours(offsetHours));
        var expected = new DateTimeOffset(2026, 12, 25, 20, 46, 0, TimeSpan.Zero);

        // Act
        var expiry = ProjectInvitationRules.GetNewInvitationExpiry(targetDate, now);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(expiry, Is.EqualTo(expected));
            Assert.That(expiry?.Offset, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [TestCase(-1, true)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    public void GetNewInvitationExpiry_AtPhilippineMidnight_UsesAnExclusiveCutoff(
        int ticksFromDeadline,
        bool expectedExpiry)
    {
        // Arrange
        var now = ProjectDeadline.AddTicks(ticksFromDeadline).ToOffset(PhilippineOffset);

        // Act
        var expiry = ProjectInvitationRules.GetNewInvitationExpiry(TargetDate, now);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(expiry, Is.EqualTo(expectedExpiry ? ProjectDeadline : (DateTimeOffset?)null));
            if (expectedExpiry)
            {
                Assert.That(expiry?.Offset, Is.EqualTo(TimeSpan.Zero));
            }
        });
    }

    [Test]
    public void GetNewInvitationExpiry_WhenPhilippineDateHasAdvanced_RejectsDespitePreviousUtcDate()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 12, 21, 0, 30, 0, PhilippineOffset);

        // Act
        var expiry = ProjectInvitationRules.GetNewInvitationExpiry(TargetDate, now);

        // Assert
        Assert.That(expiry, Is.Null);
    }

    [Test]
    public void GetNewInvitationExpiry_NearMaximumDate_ClampsWithoutAddingPastTheSupportedRange()
    {
        // Arrange
        var now = new DateTimeOffset(9999, 12, 30, 12, 0, 0, TimeSpan.Zero);

        // Act
        var expiry = ProjectInvitationRules.GetNewInvitationExpiry(DateOnly.MaxValue, now);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(expiry, Is.EqualTo(MaximumProjectDeadline));
            Assert.That(expiry?.Offset, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [Test]
    public void GetNewInvitationExpiry_AtMaximumLocalOffset_AddsSevenDaysInUtcWithoutOverflow()
    {
        // Arrange
        var now = new DateTimeOffset(9999, 12, 25, 1, 0, 0, TimeSpan.FromHours(14));
        var expected = new DateTimeOffset(9999, 12, 31, 11, 0, 0, TimeSpan.Zero);

        // Act
        var expiry = ProjectInvitationRules.GetNewInvitationExpiry(DateOnly.MaxValue, now);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(expiry, Is.EqualTo(expected));
            Assert.That(expiry?.Offset, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [Test]
    public void GetNewInvitationExpiry_AtLatestRepresentableInstant_ReturnsNullWithoutOverflow()
    {
        // Arrange
        var now = DateTimeOffset.MaxValue;

        // Act
        var expiry = ProjectInvitationRules.GetNewInvitationExpiry(DateOnly.MaxValue, now);

        // Assert
        Assert.That(expiry, Is.Null);
    }

    [Test]
    public void GetEffectiveExpiry_LegacyDecember25Token_IsClampedToDecember20ProjectDeadline()
    {
        // Arrange
        var invitation = CreateLegacyInvitation();

        // Act
        var expiry = ProjectInvitationRules.GetEffectiveExpiry(invitation);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(expiry, Is.EqualTo(ProjectDeadline));
            Assert.That(expiry?.Offset, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [Test]
    public void GetEffectiveExpiry_EarlierStoredExpiry_IsPreservedAndReturnedInUtc()
    {
        // Arrange
        var invitation = CreateLegacyInvitation();
        invitation.ExpiresAt = new DateTimeOffset(2026, 12, 19, 9, 15, 0, PhilippineOffset);
        var expected = new DateTimeOffset(2026, 12, 19, 1, 15, 0, TimeSpan.Zero);

        // Act
        var expiry = ProjectInvitationRules.GetEffectiveExpiry(invitation);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(expiry, Is.EqualTo(expected));
            Assert.That(expiry?.Offset, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [Test]
    public void GetEffectiveExpiry_WhenProjectTargetDateIsShortened_UsesTheCurrentDeadline()
    {
        // Arrange
        var invitation = CreateLegacyInvitation();
        invitation.Project.TargetEndDate = new DateOnly(2026, 12, 30);

        // Act
        var originalExpiry = ProjectInvitationRules.GetEffectiveExpiry(invitation);
        invitation.Project.TargetEndDate = TargetDate;
        var revisedExpiry = ProjectInvitationRules.GetEffectiveExpiry(invitation);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(originalExpiry, Is.EqualTo(LegacyExpiry));
            Assert.That(revisedExpiry, Is.EqualTo(ProjectDeadline));
        });
    }

    [TestCase(-1, 0, true)]
    [TestCase(-1, 8, true)]
    [TestCase(0, 0, false)]
    [TestCase(0, 8, false)]
    [TestCase(1, 0, false)]
    [TestCase(1, 8, false)]
    public void LegacyInvitation_AtProjectDeadline_DisablesBothActionsRegardlessOfCurrentOffset(
        int ticksFromDeadline,
        int offsetHours,
        bool expectedAvailable)
    {
        // Arrange
        var invitation = CreateLegacyInvitation();
        var now = ProjectDeadline.AddTicks(ticksFromDeadline)
            .ToOffset(TimeSpan.FromHours(offsetHours));

        // Act
        var pending = ProjectInvitationRules.IsPending(invitation, now);
        var state = ProjectInvitationRules.GetReviewState(
            invitation, now, alreadyMember: false, evaluationOpen: false, memberCount: 11, memberLimit: 12);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(pending, Is.EqualTo(expectedAvailable));
            Assert.That(state.CanAccept, Is.EqualTo(expectedAvailable));
            Assert.That(state.CanReject, Is.EqualTo(expectedAvailable));
            if (expectedAvailable)
            {
                Assert.That(state.UnavailableReason, Is.Null);
            }
            else
            {
                AssertDeadlineReason(state.UnavailableReason);
            }
        });
    }

    [TestCase(true, 11)]
    [TestCase(false, 12)]
    [TestCase(true, 12)]
    public void GetReviewState_PassedProjectDeadline_BlocksRejectionDespiteOtherTemporaryRestrictions(
        bool evaluationOpen,
        int memberCount)
    {
        // Arrange
        var invitation = CreateLegacyInvitation();
        var now = ProjectDeadline;

        // Act
        var state = ProjectInvitationRules.GetReviewState(
            invitation, now, alreadyMember: false, evaluationOpen: evaluationOpen,
            memberCount: memberCount, memberLimit: 12);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(state.CanAccept, Is.False);
            Assert.That(state.CanReject, Is.False);
            AssertDeadlineReason(state.UnavailableReason);
        });
    }

    [TestCase(nameof(ProjectInvitation.Project), false)]
    [TestCase(nameof(ProjectInvitation.ExpiresAt), false)]
    [TestCase(nameof(ProjectInvitation.AcceptedAt), true)]
    [TestCase(nameof(ProjectInvitation.RevokedAt), true)]
    [TestCase(nameof(Project.CompletedAt), true)]
    [TestCase(nameof(Project.ArchivedAt), true)]
    public void DeadlineCap_DoesNotMakeUnavailableInvitationsUsable(
        string unavailableProperty,
        bool expectedEffectiveExpiry)
    {
        // Arrange
        var invitation = CreateLegacyInvitation();
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var closedAt = now.AddMinutes(-1);
        switch (unavailableProperty)
        {
            case nameof(ProjectInvitation.Project):
                invitation.Project = null!;
                break;
            case nameof(ProjectInvitation.ExpiresAt):
                invitation.ExpiresAt = null;
                break;
            case nameof(ProjectInvitation.AcceptedAt):
                invitation.AcceptedAt = closedAt;
                break;
            case nameof(ProjectInvitation.RevokedAt):
                invitation.RevokedAt = closedAt;
                break;
            case nameof(Project.CompletedAt):
                invitation.Project.CompletedAt = closedAt;
                break;
            case nameof(Project.ArchivedAt):
                invitation.Project.ArchivedAt = closedAt;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(unavailableProperty));
        }

        // Act
        var expiry = ProjectInvitationRules.GetEffectiveExpiry(invitation);
        var pending = ProjectInvitationRules.IsPending(invitation, now);
        var state = ProjectInvitationRules.GetReviewState(
            invitation, now, alreadyMember: false, evaluationOpen: false, memberCount: 11, memberLimit: 12);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(expiry, Is.EqualTo(expectedEffectiveExpiry ? ProjectDeadline : (DateTimeOffset?)null));
            Assert.That(pending, Is.False);
            Assert.That(state.CanAccept, Is.False);
            Assert.That(state.CanReject, Is.False);
            Assert.That(string.IsNullOrWhiteSpace(state.UnavailableReason), Is.False);
        });
    }

    private static void AssertDeadlineReason(string? reason)
    {
        Assert.That(reason, Does.Contain("project").IgnoreCase);
        Assert.That(reason, Does.Contain("deadline").IgnoreCase);
    }

    private static ProjectInvitation CreateLegacyInvitation() => new()
    {
        Id = 12,
        ProjectId = 4,
        Project = new Project
        {
            Id = 4,
            Title = "Deadline regression project",
            Description = "An old invitation must not outlive this project's deadline.",
            StartDate = new DateOnly(2026, 12, 1),
            TargetEndDate = TargetDate
        },
        InvitedByMemberId = 7,
        RecipientEmail = "reader@example.com",
        TokenHash = new string('a', 64),
        CreatedAt = CreatedAt,
        ExpiresAt = LegacyExpiry
    };
}

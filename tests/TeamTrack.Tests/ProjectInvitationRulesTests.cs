using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class ProjectInvitationRulesTests
{
    private const string RecipientEmail = "reader@example.com";
    private const string RecipientUserId = "Recipient-42";
    private const string MissingExpiry = "MissingExpiry";
    private static readonly DateTimeOffset Now =
        new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [TestCase(false)]
    [TestCase(true)]
    public void MatchesRegisteredRecipient_MatchingAccount_DoesNotRequireEmailConfirmation(
        bool emailConfirmed)
    {
        // Arrange
        var account = CreateRecipient(emailConfirmed);

        // Act
        var result = ProjectInvitationRules.MatchesRegisteredRecipient(
            account, "READER@EXAMPLE.COM", RecipientUserId);

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public void MatchesRegisteredRecipient_UnknownAccount_ReturnsFalse()
    {
        // Arrange
        ApplicationUser? account = null;

        // Act
        var result = ProjectInvitationRules.MatchesRegisteredRecipient(
            account, RecipientEmail, RecipientUserId);

        // Assert
        Assert.That(result, Is.False);
    }

    [TestCase("other@example.com", RecipientUserId)]
    [TestCase(null, RecipientUserId)]
    [TestCase(" \t\r\n", RecipientUserId)]
    [TestCase(" reader@example.com ", RecipientUserId)]
    [TestCase(RecipientEmail, "recipient-42")]
    [TestCase(RecipientEmail, null)]
    [TestCase(RecipientEmail, " \t\r\n")]
    [TestCase(RecipientEmail, " Recipient-42 ")]
    public void MatchesRegisteredRecipient_RequiresMatchingNonblankEmailAndExactUserId(
        string? email,
        string? userId)
    {
        // Arrange
        var account = CreateRecipient(emailConfirmed: false);

        // Act
        var result = ProjectInvitationRules.MatchesRegisteredRecipient(account, email, userId);

        // Assert
        Assert.That(result, Is.False);
    }

    [TestCase(RecipientEmail, RecipientEmail, true)]
    [TestCase("Reader@Example.COM", RecipientEmail, true)]
    [TestCase("other@example.com", RecipientEmail, false)]
    [TestCase(null, RecipientEmail, false)]
    [TestCase(" \t\r\n", RecipientEmail, false)]
    [TestCase(RecipientEmail, null, false)]
    [TestCase(RecipientEmail, " \t\r\n", false)]
    [TestCase(RecipientEmail, " reader@example.com ", false)]
    [TestCase(" reader@example.com ", RecipientEmail, false)]
    public void MatchesRecipient_RequiresATargetedInvitationForTheExactEmailIgnoringCase(
        string? recipientEmail,
        string? email,
        bool expected)
    {
        // Arrange
        var invitation = CreatePendingInvitation();
        invitation.RecipientEmail = recipientEmail;

        // Act
        var result = ProjectInvitationRules.MatchesRecipient(invitation, email);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, true)]
    public void IsPending_AtExpiryBoundaryAcrossTimeZones_ReturnsExpectedResult(
        int ticksFromNow,
        bool expected)
    {
        // Arrange
        var invitation = CreatePendingInvitation();
        invitation.ExpiresAt = Now.AddTicks(ticksFromNow)
            .ToOffset(TimeSpan.FromMinutes(330));

        // Act
        var result = ProjectInvitationRules.IsPending(invitation, Now);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void IsPending_WithoutAnExpiry_ReturnsFalse()
    {
        // Arrange
        var invitation = CreatePendingInvitation();
        invitation.ExpiresAt = null;

        // Act
        var result = ProjectInvitationRules.IsPending(invitation, Now);

        // Assert
        Assert.That(result, Is.False);
    }

    [TestCase(nameof(ProjectInvitation.AcceptedAt))]
    [TestCase(nameof(ProjectInvitation.RevokedAt))]
    [TestCase(nameof(Project.CompletedAt))]
    [TestCase(nameof(Project.ArchivedAt))]
    [TestCase(nameof(ProjectInvitation.Project))]
    public void IsPending_WhenInvitationOrProjectIsUnavailable_ReturnsFalse(string unavailableState)
    {
        // Arrange
        var invitation = CreatePendingInvitation();
        MakeUnavailable(invitation, unavailableState);

        // Act
        var result = ProjectInvitationRules.IsPending(invitation, Now);

        // Assert
        Assert.That(result, Is.False);
    }

    [TestCase(false, false, 11, 12, true, true)]
    [TestCase(false, false, 12, 12, false, true)]
    [TestCase(false, false, 13, 12, false, true)]
    [TestCase(false, false, 2, 3, true, true)]
    [TestCase(false, false, 3, 3, false, true)]
    [TestCase(false, true, 11, 12, false, true)]
    [TestCase(true, false, 11, 12, false, false)]
    [TestCase(true, true, 12, 12, false, false)]
    public void GetReviewState_ForPendingInvitation_ExposesOnlyAllowedActions(
        bool alreadyMember,
        bool evaluationOpen,
        int memberCount,
        int memberLimit,
        bool expectedCanAccept,
        bool expectedCanReject)
    {
        // Arrange
        var invitation = CreatePendingInvitation();

        // Act
        var state = ProjectInvitationRules.GetReviewState(
            invitation, Now, alreadyMember, evaluationOpen, memberCount, memberLimit);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(state.CanAccept, Is.EqualTo(expectedCanAccept));
            Assert.That(state.CanReject, Is.EqualTo(expectedCanReject));
            if (expectedCanAccept)
            {
                Assert.That(state.UnavailableReason, Is.Null);
            }
            else
            {
                Assert.That(string.IsNullOrWhiteSpace(state.UnavailableReason), Is.False);
            }
        });
    }

    [TestCase(nameof(ProjectInvitation.AcceptedAt))]
    [TestCase(nameof(ProjectInvitation.RevokedAt))]
    [TestCase(nameof(ProjectInvitation.ExpiresAt))]
    [TestCase(MissingExpiry)]
    [TestCase(nameof(Project.CompletedAt))]
    [TestCase(nameof(Project.ArchivedAt))]
    [TestCase(nameof(ProjectInvitation.Project))]
    public void GetReviewState_ForUnavailableInvitation_DisablesBothActions(string unavailableState)
    {
        // Arrange
        var invitation = CreatePendingInvitation();
        MakeUnavailable(invitation, unavailableState);

        // Act
        var state = ProjectInvitationRules.GetReviewState(
            invitation, Now, alreadyMember: false, evaluationOpen: false, memberCount: 11, memberLimit: 12);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(state.CanAccept, Is.False);
            Assert.That(state.CanReject, Is.False);
            Assert.That(string.IsNullOrWhiteSpace(state.UnavailableReason), Is.False);
        });
    }

    private static ApplicationUser CreateRecipient(bool emailConfirmed) => new()
    {
        Id = RecipientUserId,
        Email = RecipientEmail,
        EmailConfirmed = emailConfirmed,
        FullName = "Registered teammate"
    };

    private static ProjectInvitation CreatePendingInvitation() => new()
    {
        Id = 12,
        ProjectId = 4,
        Project = new Project
        {
            Id = 4,
            Title = "Team workspace",
            Description = "A project accepting new teammates.",
            StartDate = new DateOnly(2026, 12, 1),
            TargetEndDate = new DateOnly(2026, 12, 31)
        },
        InvitedByMemberId = 7,
        RecipientEmail = RecipientEmail,
        TokenHash = new string('a', 64),
        CreatedAt = Now.AddDays(-1),
        ExpiresAt = Now.AddDays(1)
    };

    private static void MakeUnavailable(ProjectInvitation invitation, string unavailableState)
    {
        var closedAt = Now.AddMinutes(-1);
        switch (unavailableState)
        {
            case nameof(ProjectInvitation.AcceptedAt):
                invitation.AcceptedAt = closedAt;
                break;
            case nameof(ProjectInvitation.RevokedAt):
                invitation.RevokedAt = closedAt;
                break;
            case nameof(ProjectInvitation.ExpiresAt):
                invitation.ExpiresAt = Now;
                break;
            case MissingExpiry:
                invitation.ExpiresAt = null;
                break;
            case nameof(Project.CompletedAt):
                invitation.Project.CompletedAt = closedAt;
                break;
            case nameof(Project.ArchivedAt):
                invitation.Project.ArchivedAt = closedAt;
                break;
            case nameof(ProjectInvitation.Project):
                invitation.Project = null!;
                break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(unavailableState), unavailableState, "Unsupported invitation state.");
        }
    }
}

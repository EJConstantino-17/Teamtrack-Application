using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class AccountDeletionRulesTests
{
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public void GetBlockers_HistoricalMembershipOrClosedProject_DoesNotBlockDeletion(
        bool activeMember,
        bool projectClosed)
    {
        // Arrange
        var responsibility = Responsibility() with
        {
            IsActiveMember = activeMember,
            IsProjectClosed = projectClosed,
            IsLeader = true,
            EvaluationOpen = true,
            SoleUnfinishedTaskCount = 3
        };

        // Act
        var blockers = AccountDeletionRules.GetBlockers([responsibility]);

        // Assert
        Assert.That(blockers, Is.Empty);
    }

    [Test]
    public void GetBlockers_ActiveMemberWithoutOutstandingResponsibilities_CanLeave()
    {
        // Arrange
        var responsibility = Responsibility();

        // Act
        var blockers = AccountDeletionRules.GetBlockers([responsibility]);

        // Assert
        Assert.That(blockers, Is.Empty);
    }

    [TestCase(0, AccountDeletionBlockerKind.CloseSoloProject)]
    [TestCase(1, AccountDeletionBlockerKind.CloseSoloProject)]
    [TestCase(2, AccountDeletionBlockerKind.TransferLeadership)]
    [TestCase(12, AccountDeletionBlockerKind.TransferLeadership)]
    public void GetBlockers_ActiveLeader_RequiresAnAvailableHandoffOrProjectClosure(
        int activeMemberCount,
        AccountDeletionBlockerKind expectedKind)
    {
        // Arrange
        var responsibility = Responsibility() with
        {
            IsLeader = true,
            ActiveMemberCount = activeMemberCount
        };

        // Act
        var blockers = AccountDeletionRules.GetBlockers([responsibility]);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(blockers.Select(item => item.Kind), Is.EqualTo(new[] { expectedKind }));
            Assert.That(blockers.Single().ProjectId, Is.EqualTo(responsibility.ProjectId));
            Assert.That(blockers.Single().ProjectTitle, Is.EqualTo(responsibility.ProjectTitle));
            Assert.That(string.IsNullOrWhiteSpace(blockers.Single().Message), Is.False);
        });
    }

    [TestCase(false, 0)]
    [TestCase(true, 1)]
    public void GetBlockers_PeerEvaluation_BlocksOnlyWhileOpen(bool evaluationOpen, int expectedCount)
    {
        // Arrange
        var responsibility = Responsibility() with { EvaluationOpen = evaluationOpen };

        // Act
        var blockers = AccountDeletionRules.GetBlockers([responsibility]);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(blockers.Count, Is.EqualTo(expectedCount));
            Assert.That(blockers.All(item => item.Kind == AccountDeletionBlockerKind.EvaluationOpen), Is.True);
        });
    }

    [TestCase(0, 0)]
    [TestCase(1, 1)]
    [TestCase(3, 1)]
    public void GetBlockers_SoleUnfinishedTasks_RequireReassignmentOncePerProject(
        int taskCount,
        int expectedCount)
    {
        // Arrange
        var responsibility = Responsibility() with { SoleUnfinishedTaskCount = taskCount };

        // Act
        var blockers = AccountDeletionRules.GetBlockers([responsibility]);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(blockers.Count, Is.EqualTo(expectedCount));
            Assert.That(blockers.All(item => item.Kind == AccountDeletionBlockerKind.ReassignTasks), Is.True);
        });
    }

    [Test]
    public void GetBlockers_SeveralResponsibilities_ReturnsEveryRequiredAction()
    {
        // Arrange
        var responsibility = Responsibility() with
        {
            IsLeader = true,
            EvaluationOpen = true,
            SoleUnfinishedTaskCount = 2
        };

        // Act
        var blockers = AccountDeletionRules.GetBlockers([responsibility]);

        // Assert
        Assert.That(blockers.Select(item => item.Kind), Is.EquivalentTo(new[]
        {
            AccountDeletionBlockerKind.TransferLeadership,
            AccountDeletionBlockerKind.EvaluationOpen,
            AccountDeletionBlockerKind.ReassignTasks
        }));
    }

    [Test]
    public void GetBlockers_MultipleProjects_RetainsEachActiveProjectWithoutHistoricalBlockers()
    {
        // Arrange
        var responsibilities = new[]
        {
            Responsibility() with { ProjectId = 40, ProjectTitle = "Design", IsLeader = true, SoleUnfinishedTaskCount = 1 },
            Responsibility() with { ProjectId = 20, IsActiveMember = false, IsLeader = true },
            Responsibility() with { ProjectId = 10, ProjectTitle = "Research", EvaluationOpen = true },
            Responsibility() with { ProjectId = 30, IsProjectClosed = true, IsLeader = true, SoleUnfinishedTaskCount = 1 }
        };

        // Act
        var blockers = AccountDeletionRules.GetBlockers(responsibilities);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(blockers.Select(item => (item.ProjectId, item.Kind)), Is.EquivalentTo(new[]
            {
                (40, AccountDeletionBlockerKind.TransferLeadership),
                (40, AccountDeletionBlockerKind.ReassignTasks),
                (10, AccountDeletionBlockerKind.EvaluationOpen)
            }));
            Assert.That(blockers.Where(item => item.ProjectId == 40).Select(item => item.ProjectTitle),
                Is.All.EqualTo("Design"));
            Assert.That(blockers.Single(item => item.ProjectId == 10).ProjectTitle, Is.EqualTo("Research"));
        });
    }

    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    public void Eligibility_CanDelete_RequiresAnExistingAccountWithNoBlockers(
        bool accountExists,
        bool hasBlocker,
        bool expected)
    {
        // Arrange
        AccountDeletionBlocker[] blockers = hasBlocker
            ? [new(4, "Team project", AccountDeletionBlockerKind.TransferLeadership, "Transfer leadership.")]
            : [];
        var eligibility = new AccountDeletionEligibility(accountExists, RequirePassword: true, blockers);

        // Act
        var canDelete = eligibility.CanDelete;

        // Assert
        Assert.That(canDelete, Is.EqualTo(expected));
    }

    [Test]
    public void CreateHistoryIdentity_HasNoLoginCredentialsOrContactDetails()
    {
        // Arrange: the history identity needs no data from the departing account.

        // Act
        var identity = AccountDeletionRules.CreateHistoryIdentity();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(identity.FullName, Is.EqualTo("Deleted member"));
            Assert.That(identity.UserName, Is.Null);
            Assert.That(identity.NormalizedUserName, Is.Null);
            Assert.That(identity.Email, Is.Null);
            Assert.That(identity.NormalizedEmail, Is.Null);
            Assert.That(identity.PasswordHash, Is.Null);
            Assert.That(identity.PhoneNumber, Is.Null);
            Assert.That(identity.EmailConfirmed, Is.False);
            Assert.That(identity.PhoneNumberConfirmed, Is.False);
            Assert.That(identity.TwoFactorEnabled, Is.False);
            Assert.That(identity.LockoutEnabled, Is.True);
            Assert.That(identity.LockoutEnd, Is.EqualTo(DateTimeOffset.MaxValue));
            Assert.That(identity.AccessFailedCount, Is.Zero);
            Assert.That(string.IsNullOrWhiteSpace(identity.SecurityStamp), Is.False);
            Assert.That(string.IsNullOrWhiteSpace(identity.ConcurrencyStamp), Is.False);
        });
    }

    [Test]
    public void CreateHistoryIdentity_SeparateDeletedAccounts_ReceiveDistinctIdentitiesAndStamps()
    {
        // Arrange: both deleted accounts may have belonged to the same project.

        // Act
        var first = AccountDeletionRules.CreateHistoryIdentity();
        var second = AccountDeletionRules.CreateHistoryIdentity();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(Guid.TryParse(first.Id, out _), Is.True);
            Assert.That(Guid.TryParse(second.Id, out _), Is.True);
            Assert.That(first.Id, Is.Not.EqualTo(second.Id));
            Assert.That(first.SecurityStamp, Is.Not.EqualTo(second.SecurityStamp));
            Assert.That(first.ConcurrencyStamp, Is.Not.EqualTo(second.ConcurrencyStamp));
        });
    }

    private static AccountProjectResponsibility Responsibility() => new(
        ProjectId: 4,
        ProjectTitle: "Team project",
        IsActiveMember: true,
        IsLeader: false,
        IsProjectClosed: false,
        ActiveMemberCount: 2,
        EvaluationOpen: false,
        SoleUnfinishedTaskCount: 0);
}

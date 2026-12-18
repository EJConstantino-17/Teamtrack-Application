using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

// Opt in only after setting TEAMTRACK_TEST_SQL_CONNECTION to a SQL Server connection
// with CREATE/DROP DATABASE permission. Initial Catalog must be absent or master;
// application settings and application databases are never used by this fixture.
// Run from the application directory:
// dotnet test tests/TeamTrack.Tests/TeamTrack.Tests.csproj --filter "FullyQualifiedName~TeamTrack.Tests.AccountDeletionIntegrationTests"
// The fixture creates/migrates one random database and drops only that generated database.
[TestFixture]
[Explicit("Requires TEAMTRACK_TEST_SQL_CONNECTION; creates and drops a uniquely named SQL Server test database.")]
[Category("SqlServerIntegration")]
[NonParallelizable]
public sealed class AccountDeletionIntegrationTests
{
    private const string DatabasePrefix = "TeamTrackAccountDeletionTests_";
    private const string Password = "Deletion-Test9!";
    private static readonly DateTimeOffset RecordedAt =
        new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FutureExpiry =
        new(2099, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private readonly FailBeforeUserDeletionInterceptor failure = new();
    private ServiceProvider? provider;
    private Guid databaseNonce;
    private string databaseName = string.Empty;
    private string adminConnectionString = string.Empty;
    private string databaseConnectionString = string.Empty;
    private bool databaseCreated;

    [OneTimeSetUp]
    public async Task CreateAndMigrateAnIsolatedDatabase()
    {
        var supplied = Environment.GetEnvironmentVariable("TEAMTRACK_TEST_SQL_CONNECTION");
        if (string.IsNullOrWhiteSpace(supplied))
        {
            Assert.Ignore("Set TEAMTRACK_TEST_SQL_CONNECTION explicitly to run the SQL Server integration fixture.");
            return;
        }

        var connection = new SqlConnectionStringBuilder(supplied);
        Assert.That(string.IsNullOrWhiteSpace(connection.DataSource), Is.False,
            "The test connection must name a SQL Server explicitly.");
        Assert.That(string.IsNullOrWhiteSpace(connection.AttachDBFilename), Is.True,
            "Attaching an existing database file is not allowed.");
        Assert.That(string.IsNullOrWhiteSpace(connection.InitialCatalog)
            || string.Equals(connection.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase), Is.True,
            "Initial Catalog must be absent or master. Existing application databases are not accepted.");

        connection.InitialCatalog = "master";
        connection.Pooling = false;
        connection.ConnectTimeout = 15;
        connection.ApplicationName = "TeamTrack account deletion integration tests";
        adminConnectionString = connection.ConnectionString;
        databaseNonce = Guid.NewGuid();
        databaseName = DatabasePrefix + databaseNonce.ToString("N");
        RequireGeneratedDatabaseName();
        connection.InitialCatalog = databaseName;
        databaseConnectionString = connection.ConnectionString;

        await using (var admin = new SqlConnection(adminConnectionString))
        {
            await admin.OpenAsync();
            await using var command = admin.CreateCommand();
            command.CommandTimeout = 60;
            command.CommandText = $"""
                IF DB_ID(@databaseName) IS NOT NULL
                    THROW 51020, 'Refusing to reuse an existing test database.', 1;
                CREATE DATABASE [{databaseName}];
                """;
            command.Parameters.Add("@databaseName", SqlDbType.NVarChar, 128).Value = databaseName;
            await command.ExecuteNonQueryAsync();
            databaseCreated = true;
        }

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlServer(databaseConnectionString).AddInterceptors(failure));
            services.AddIdentityCore<ApplicationUser>(options =>
                {
                    options.Password.RequiredLength = 8;
                    options.User.RequireUniqueEmail = true;
                    // AddDefaultIdentity in Program uses this key length; match the migration model.
                    options.Stores.MaxLengthForKeys = 128;
                })
                .AddRoles<IdentityRole>()
                .AddEntityFrameworkStores<ApplicationDbContext>();
            provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });
            await using var scope = NewScope();
            // EnsureCreated would omit the migration's append-only SQL trigger.
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
        }
        catch
        {
            await DropOnlyTheDatabaseCreatedByThisFixture();
            throw;
        }
    }

    [SetUp]
    public void ResetFailureInjection()
    {
        failure.TargetUserId = null;
        failure.WasTriggered = false;
    }

    [OneTimeTearDown]
    public async Task DropOnlyTheDatabaseCreatedByThisFixture()
    {
        if (provider is not null)
        {
            await provider.DisposeAsync();
            provider = null;
        }
        if (!databaseCreated)
        {
            return;
        }

        RequireGeneratedDatabaseName();
        await using var admin = new SqlConnection(adminConnectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = $"""
            IF DB_ID(@databaseName) IS NOT NULL
            BEGIN
                ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{databaseName}];
            END;
            """;
        command.Parameters.Add("@databaseName", SqlDbType.NVarChar, 128).Value = databaseName;
        await command.ExecuteNonQueryAsync();
        databaseCreated = false;
    }

    [Test]
    public async Task DeleteAsync_FormerGroupCreator_PreservesSharedHistoryAndTheAppendOnlyTrigger()
    {
        // Arrange
        var seed = await SeedProjectAsync(creatorIsDeparting: true, taskStatus: ProjectTaskStatus.Done);
        var history = await AddHistoryAsync(seed);

        // Act
        var result = await Service().DeleteAsync(seed.UserId, new(true, Password));

        // Assert: reload from a different scope, not the workflow's tracked entities.
        Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var group = await db.ProjectGroups.AsNoTracking().SingleAsync(item => item.Id == seed.GroupId);
        var member = await db.ProjectMembers.AsNoTracking().Include(item => item.User)
            .SingleAsync(item => item.Id == seed.MemberId);
        var task = await db.ProjectTasks.AsNoTracking().SingleAsync(item => item.Id == seed.TaskId);
        var deliverable = await db.Deliverables.AsNoTracking().SingleAsync(item => item.Id == history.DeliverableId);
        var invitation = await db.ProjectInvitations.AsNoTracking().SingleAsync(item => item.Id == history.InvitationId);
        var activity = await db.ProjectActivities.AsNoTracking().SingleAsync(item => item.Id == seed.ActivityId);
        var evaluation = await db.PeerEvaluations.AsNoTracking().SingleAsync(item => item.ProjectId == seed.ProjectId);
        var submissionExists = await db.PeerEvaluationSubmissions.AnyAsync(item =>
            item.ProjectId == seed.ProjectId && item.RaterMemberId == seed.MemberId);
        var rating = await db.PeerRatings.AsNoTracking().SingleAsync(item =>
            item.ProjectId == seed.ProjectId && item.RaterMemberId == seed.MemberId);
        var originalExists = await db.Users.AnyAsync(item => item.Id == seed.UserId);
        var departureEvents = await db.ProjectActivities.CountAsync(item =>
            item.ProjectId == seed.ProjectId && item.ActorMemberId == seed.MemberId && item.EventType == "AccountDeleted");
        Assert.Multiple(() =>
        {
            Assert.That(originalExists, Is.False);
            Assert.That(group.CreatedById, Is.EqualTo(member.UserId));
            Assert.That(member.UserId, Is.Not.EqualTo(seed.UserId));
            Assert.That(member.User.FullName, Is.EqualTo("Deleted member"));
            Assert.That(member.RemovedAt, Is.Not.Null);
            Assert.That(member.IsLeader, Is.False);
            Assert.That(task.ApprovedByMemberId, Is.EqualTo(seed.MemberId));
            Assert.That(task.Status, Is.EqualTo(ProjectTaskStatus.Done));
            Assert.That(deliverable.SubmittedByMemberId, Is.EqualTo(seed.MemberId));
            Assert.That(deliverable.LinkUrl, Is.EqualTo("https://example.test/shared-evidence"));
            Assert.That(invitation.AcceptedByMemberId, Is.EqualTo(seed.MemberId));
            Assert.That(invitation.AcceptedAt, Is.EqualTo(RecordedAt.AddDays(2)));
            Assert.That(invitation.RevokedAt, Is.Null);
            Assert.That(evaluation.OpenedByMemberId, Is.EqualTo(seed.MemberId));
            Assert.That(submissionExists, Is.True);
            Assert.That(rating.RatedMemberId, Is.EqualTo(seed.LeaderMemberId));
            Assert.That(rating.QualityOfWork, Is.EqualTo(4));
            Assert.That(activity.ActorMemberId, Is.EqualTo(seed.MemberId));
            Assert.That(activity.Description, Is.EqualTo("Historical activity must remain unchanged."));
            Assert.That(activity.OccurredAt, Is.EqualTo(RecordedAt));
            Assert.That(departureEvents, Is.EqualTo(1));
        });

        var triggerError = Assert.ThrowsAsync<SqlException>(async () => await AttemptActivityRewriteAsync(seed.ActivityId));
        Assert.That(triggerError!.Number, Is.EqualTo(51000), "The real migration trigger must still reject history rewrites.");
    }

    [Test]
    public async Task DeleteAsync_MemberWhoDidNotCreateTheGroup_PreservesTheHumanGroupOwner()
    {
        // Arrange
        var seed = await SeedProjectAsync();

        // Act
        var result = await Service().DeleteAsync(seed.UserId, new(true, Password));

        // Assert
        Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var owner = await db.ProjectGroups.Where(item => item.Id == seed.GroupId).Select(item => item.CreatedById).SingleAsync();
        var member = await db.ProjectMembers.AsNoTracking().SingleAsync(item => item.Id == seed.MemberId);
        var leader = await db.ProjectMembers.AsNoTracking().SingleAsync(item => item.Id == seed.LeaderMemberId);
        Assert.Multiple(() =>
        {
            Assert.That(owner, Is.EqualTo(seed.LeaderUserId));
            Assert.That(leader.UserId, Is.EqualTo(seed.LeaderUserId));
            Assert.That(leader.IsLeader, Is.True);
            Assert.That(leader.RemovedAt, Is.Null);
            Assert.That(member.UserId, Is.Not.EqualTo(seed.UserId));
            Assert.That(member.RemovedAt, Is.Not.Null);
        });
    }

    [Test]
    public async Task DeleteAsync_TwoMembersOfOneProject_KeepDistinctHistoryIdentitiesAndMemberIds()
    {
        // Arrange
        var seed = await SeedProjectAsync();
        string secondUserId;
        int secondMemberId;
        await using (var scope = NewScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var second = await CreateUserAsync(scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
            var member = new ProjectMember
            {
                ProjectId = seed.ProjectId, UserId = second.Id, JoinedAt = RecordedAt
            };
            db.ProjectMembers.Add(member);
            await db.SaveChangesAsync();
            secondUserId = second.Id;
            secondMemberId = member.Id;
        }

        // Act
        var firstResult = await Service().DeleteAsync(seed.UserId, new(true, Password));
        var secondResult = await Service().DeleteAsync(secondUserId, new(true, Password));

        // Assert
        await using var verify = NewScope();
        var database = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var formerMembers = await database.ProjectMembers.AsNoTracking()
            .Where(item => item.Id == seed.MemberId || item.Id == secondMemberId).ToListAsync();
        var originalUsers = await database.Users.CountAsync(item => item.Id == seed.UserId || item.Id == secondUserId);
        Assert.Multiple(() =>
        {
            Assert.That(firstResult.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
            Assert.That(secondResult.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
            Assert.That(formerMembers.Select(item => item.Id), Is.EquivalentTo(new[] { seed.MemberId, secondMemberId }));
            Assert.That(formerMembers.Select(item => item.UserId).Distinct().Count(), Is.EqualTo(2));
            Assert.That(formerMembers.All(item => item.RemovedAt is not null && !item.IsLeader), Is.True);
            Assert.That(originalUsers, Is.Zero);
        });
    }

    [Test]
    public async Task DeleteAsync_AccountWithoutHistory_DoesNotCreateAPlaceholderAndCannotBeDeletedTwice()
    {
        // Arrange
        string userId;
        int originalUserCount;
        await using (var scope = NewScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            originalUserCount = await db.Users.CountAsync();
            var user = await CreateUserAsync(scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
            userId = user.Id;
        }

        // Act
        var firstResult = await Service().DeleteAsync(userId, new(true, Password));
        var repeatedResult = await Service().DeleteAsync(userId, new(true, Password));

        // Assert
        await using var verify = NewScope();
        var database = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var userExists = await database.Users.AnyAsync(item => item.Id == userId);
        var finalUserCount = await database.Users.CountAsync();
        var eligibility = await Service().GetEligibilityAsync(userId);
        Assert.Multiple(() =>
        {
            Assert.That(firstResult.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
            Assert.That(repeatedResult.Status, Is.EqualTo(AccountDeletionStatus.NotFound));
            Assert.That(userExists, Is.False);
            Assert.That(finalUserCount, Is.EqualTo(originalUserCount));
            Assert.That(eligibility.AccountExists, Is.False);
            Assert.That(eligibility.CanDelete, Is.False);
        });
    }

    [Test]
    public async Task DeleteAsync_RemovesOriginalIdentityRolesClaimsLoginsAndTokensThroughTheRealStore()
    {
        // Arrange
        var seed = await SeedProjectAsync();
        var roleName = "DeletionTestRole-" + Guid.NewGuid().ToString("N");
        var providerKey = "external-" + seed.UserId;
        await using (var scope = NewScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
            var user = (await users.FindByIdAsync(seed.UserId))!;
            RequireSuccess(await roles.CreateAsync(new IdentityRole(roleName)));
            RequireSuccess(await users.AddToRoleAsync(user, roleName));
            RequireSuccess(await users.AddClaimAsync(user, new Claim("deletion-test", "original-account")));
            RequireSuccess(await users.AddLoginAsync(user, new UserLoginInfo("TestExternal", providerKey, "Test external login")));
            RequireSuccess(await users.SetAuthenticationTokenAsync(user, "TestExternal", "refresh_token", "test-only-token"));
        }

        // Act
        var result = await Service().DeleteAsync(seed.UserId, new(true, Password));

        // Assert
        Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
        await using var verify = NewScope();
        var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var manager = verify.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var byId = await manager.FindByIdAsync(seed.UserId);
        var byName = await manager.FindByNameAsync(seed.Email);
        var byEmail = await manager.FindByEmailAsync(seed.Email);
        var byLogin = await manager.FindByLoginAsync("TestExternal", providerKey);
        var roleRows = await db.UserRoles.CountAsync(item => item.UserId == seed.UserId);
        var claimRows = await db.UserClaims.CountAsync(item => item.UserId == seed.UserId);
        var loginRows = await db.UserLogins.CountAsync(item => item.UserId == seed.UserId);
        var tokenRows = await db.UserTokens.CountAsync(item => item.UserId == seed.UserId);
        var historyId = await db.ProjectMembers.Where(item => item.Id == seed.MemberId).Select(item => item.UserId).SingleAsync();
        var historyUser = (await manager.FindByIdAsync(historyId))!;
        var historyHasPassword = await manager.HasPasswordAsync(historyUser);
        var historyLockedOut = await manager.IsLockedOutAsync(historyUser);
        var roleStillExists = await db.Roles.AnyAsync(item => item.Name == roleName);
        Assert.Multiple(() =>
        {
            Assert.That(byId, Is.Null);
            Assert.That(byName, Is.Null);
            Assert.That(byEmail, Is.Null);
            Assert.That(byLogin, Is.Null);
            Assert.That(roleRows + claimRows + loginRows + tokenRows, Is.Zero);
            Assert.That(historyHasPassword, Is.False);
            Assert.That(historyLockedOut, Is.True);
            Assert.That(historyUser.UserName, Is.Null);
            Assert.That(historyUser.Email, Is.Null);
            Assert.That(roleStillExists, Is.True);
        });
    }

    [TestCase("wrong-password", AccountDeletionStatus.InvalidPassword)]
    [TestCase("leader", AccountDeletionStatus.Blocked)]
    [TestCase("evaluation", AccountDeletionStatus.Blocked)]
    public async Task DeleteAsync_RejectedRequest_DoesNotChangeCredentialsOrHistory(
        string restriction,
        AccountDeletionStatus expectedStatus)
    {
        // Arrange
        var seed = await SeedProjectAsync(creatorIsDeparting: true);
        await using (var scope = NewScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (restriction == "leader")
            {
                (await db.ProjectMembers.FindAsync(seed.MemberId))!.IsLeader = true;
                (await db.ProjectMembers.FindAsync(seed.LeaderMemberId))!.IsLeader = false;
            }
            if (restriction == "evaluation")
            {
                db.PeerEvaluations.Add(new PeerEvaluation
                {
                    ProjectId = seed.ProjectId, OpenedByMemberId = seed.LeaderMemberId, OpenedAt = RecordedAt
                });
            }
            await db.SaveChangesAsync();
        }
        var before = await ReadStoredStateAsync(seed);
        var password = restriction == "wrong-password" ? "Not-The-Password9!" : Password;

        // Act
        var result = await Service().DeleteAsync(seed.UserId, new(true, password));

        // Assert
        var after = await ReadStoredStateAsync(seed);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(expectedStatus));
            Assert.That(after, Is.EqualTo(before));
            if (expectedStatus == AccountDeletionStatus.Blocked)
            {
                Assert.That(result.Blockers, Is.Not.Empty);
            }
        });
    }

    [TestCase(ProjectTaskStatus.NotStarted, "none", false)]
    [TestCase(ProjectTaskStatus.InProgress, "none", false)]
    [TestCase(ProjectTaskStatus.ForReview, "none", false)]
    [TestCase(ProjectTaskStatus.InProgress, "removed", false)]
    [TestCase(ProjectTaskStatus.InProgress, "unassigned", false)]
    [TestCase(ProjectTaskStatus.InProgress, "different-task", false)]
    [TestCase(ProjectTaskStatus.InProgress, "active", true)]
    [TestCase(ProjectTaskStatus.Done, "none", true)]
    public async Task DeleteAsync_TaskResponsibility_RequiresAnActiveAssigneeOfTheSameUnfinishedTask(
        ProjectTaskStatus taskStatus,
        string coassigneeState,
        bool expectedAllowed)
    {
        // Arrange
        var seed = await SeedProjectAsync(taskStatus: taskStatus, coassigneeState: coassigneeState);

        // Act
        var eligibility = await Service().GetEligibilityAsync(seed.UserId);
        var result = await Service().DeleteAsync(seed.UserId, new(true, Password));

        // Assert
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var assignment = await db.TaskAssignments.AsNoTracking().SingleAsync(item =>
            item.ProjectId == seed.ProjectId && item.ProjectTaskId == seed.TaskId && item.ProjectMemberId == seed.MemberId);
        var member = await db.ProjectMembers.AsNoTracking().SingleAsync(item => item.Id == seed.MemberId);
        Assert.Multiple(() =>
        {
            Assert.That(eligibility.CanDelete, Is.EqualTo(expectedAllowed));
            Assert.That(result.Status, Is.EqualTo(expectedAllowed ? AccountDeletionStatus.Succeeded : AccountDeletionStatus.Blocked));
            if (expectedAllowed)
            {
                Assert.That(member.RemovedAt, Is.Not.Null);
                Assert.That(assignment.UnassignedAt.HasValue, Is.EqualTo(taskStatus != ProjectTaskStatus.Done));
                if (taskStatus == ProjectTaskStatus.Done)
                {
                    Assert.That(assignment.CompletedAt, Is.EqualTo(RecordedAt.AddDays(2)));
                }
            }
            else
            {
                Assert.That(eligibility.Blockers.Select(item => item.Kind), Does.Contain(AccountDeletionBlockerKind.ReassignTasks));
                Assert.That(member.UserId, Is.EqualTo(seed.UserId));
                Assert.That(member.RemovedAt, Is.Null);
                Assert.That(assignment.UnassignedAt, Is.Null);
            }
        });
    }

    [Test]
    public async Task DeleteAsync_RevokesPendingInvitations_AndReusedEmailCannotInheritAnOldCode()
    {
        // Arrange
        var seed = await SeedProjectAsync();
        var received = NewInvitation(seed, seed.Email.ToUpperInvariant(), sentByDeparting: false);
        var sent = NewInvitation(seed, seed.LeaderEmail, sentByDeparting: true);
        var unrelated = NewInvitation(seed, seed.LeaderEmail, sentByDeparting: false);
        var accepted = NewInvitation(seed, seed.Email, sentByDeparting: false);
        accepted.Invitation.AcceptedAt = RecordedAt.AddDays(2);
        accepted.Invitation.AcceptedByMemberId = seed.MemberId;
        var previouslyRevoked = NewInvitation(seed, seed.Email, sentByDeparting: false);
        previouslyRevoked.Invitation.RevokedAt = RecordedAt.AddDays(1);
        await using (var scope = NewScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ProjectInvitations.AddRange(received.Invitation, sent.Invitation, unrelated.Invitation,
                accepted.Invitation, previouslyRevoked.Invitation);
            await db.SaveChangesAsync();
        }

        // Act
        var result = await Service().DeleteAsync(seed.UserId, new(true, Password));

        // Assert the deletion before attempting a new registration with the released email.
        Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
        await using var verify = NewScope();
        var database = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = verify.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var replacement = await CreateUserAsync(users, seed.Email);
        var acceptance = await new ProjectWorkspaceService(database).AcceptAsync(
            received.Code, replacement.Id, replacement.Email, CancellationToken.None);
        var invitations = await database.ProjectInvitations.AsNoTracking()
            .Where(item => item.ProjectId == seed.ProjectId).ToDictionaryAsync(item => item.Id);
        var replacementMembership = await database.ProjectMembers.AnyAsync(item =>
            item.ProjectId == seed.ProjectId && item.UserId == replacement.Id);
        Assert.Multiple(() =>
        {
            Assert.That(replacement.Id, Is.Not.EqualTo(seed.UserId));
            Assert.That(acceptance.Result, Is.EqualTo(WorkspaceResult.Unavailable));
            Assert.That(replacementMembership, Is.False);
            Assert.That(invitations[received.Invitation.Id].RevokedAt, Is.Not.Null);
            Assert.That(invitations[received.Invitation.Id].RecipientEmail, Is.EqualTo(seed.Email.ToUpperInvariant()));
            Assert.That(invitations[sent.Invitation.Id].RevokedAt, Is.Not.Null);
            Assert.That(invitations[unrelated.Invitation.Id].RevokedAt, Is.Null);
            Assert.That(invitations[accepted.Invitation.Id].AcceptedAt, Is.EqualTo(RecordedAt.AddDays(2)));
            Assert.That(invitations[accepted.Invitation.Id].RevokedAt, Is.Null);
            Assert.That(invitations[previouslyRevoked.Invitation.Id].RevokedAt, Is.EqualTo(RecordedAt.AddDays(1)));
        });
    }

    [Test]
    public async Task DeleteAsync_WhenIdentityDeletionFails_RollsBackHistoryRewiringAndRevocations()
    {
        // Arrange
        var seed = await SeedProjectAsync(creatorIsDeparting: true,
            taskStatus: ProjectTaskStatus.InProgress, coassigneeState: "active");
        await using (var scope = NewScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ProjectInvitations.Add(NewInvitation(seed, seed.Email, sentByDeparting: false).Invitation);
            await db.SaveChangesAsync();
        }
        var before = await ReadStoredStateAsync(seed);
        failure.TargetUserId = seed.UserId;

        // Act
        var result = await Service().DeleteAsync(seed.UserId, new(true, Password));

        // Assert
        var after = await ReadStoredStateAsync(seed);
        Assert.Multiple(() =>
        {
            Assert.That(failure.WasTriggered, Is.True, "The injected failure must occur at the Identity delete save.");
            Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Failed));
            Assert.That(after, Is.EqualTo(before));
        });
        await using var verify = NewScope();
        var users = verify.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var original = (await users.FindByIdAsync(seed.UserId))!;
        Assert.That(await users.CheckPasswordAsync(original, Password), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeleteAsync_LeaderInAClosedProject_DoesNotLoseHistoricalAssignments(bool archived)
    {
        // Arrange
        var seed = await SeedProjectAsync(creatorIsDeparting: true, taskStatus: ProjectTaskStatus.InProgress);
        await using (var scope = NewScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var project = (await db.Projects.FindAsync(seed.ProjectId))!;
            if (archived) project.ArchivedAt = RecordedAt.AddDays(3);
            else project.CompletedAt = RecordedAt.AddDays(3);
            (await db.ProjectMembers.FindAsync(seed.MemberId))!.IsLeader = true;
            (await db.ProjectMembers.FindAsync(seed.LeaderMemberId))!.IsLeader = false;
            await db.SaveChangesAsync();
        }

        // Act
        var result = await Service().DeleteAsync(seed.UserId, new(true, Password));

        // Assert
        await using var verify = NewScope();
        var database = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var assignment = await database.TaskAssignments.AsNoTracking().SingleAsync(item =>
            item.ProjectId == seed.ProjectId && item.ProjectMemberId == seed.MemberId);
        var member = await database.ProjectMembers.AsNoTracking().SingleAsync(item => item.Id == seed.MemberId);
        var oldActivity = await database.ProjectActivities.AsNoTracking().SingleAsync(item => item.Id == seed.ActivityId);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
            Assert.That(member.IsLeader, Is.False);
            Assert.That(member.RemovedAt, Is.Not.Null);
            Assert.That(assignment.AssignedAt, Is.EqualTo(RecordedAt));
            Assert.That(assignment.UnassignedAt, Is.Null);
            Assert.That(oldActivity.Description, Is.EqualTo("Historical activity must remain unchanged."));
        });
    }

    private AccountDeletionService Service() => new(
        (provider ?? throw new InvalidOperationException("Test services are unavailable.")).GetRequiredService<IServiceScopeFactory>(),
        NullLogger<AccountDeletionService>.Instance);

    private AsyncServiceScope NewScope() =>
        (provider ?? throw new InvalidOperationException("Test services are unavailable.")).CreateAsyncScope();

    private void RequireGeneratedDatabaseName()
    {
        if (databaseNonce == Guid.Empty || databaseName != DatabasePrefix + databaseNonce.ToString("N"))
        {
            throw new InvalidOperationException("Refusing a database name not generated by this fixture.");
        }
    }

    private static void RequireSuccess(IdentityResult result) =>
        Assert.That(result.Succeeded, Is.True, string.Join("; ", result.Errors.Select(error => error.Code + ": " + error.Description)));

    private static async Task<ApplicationUser> CreateUserAsync(UserManager<ApplicationUser> users, string? email = null)
    {
        var id = Guid.NewGuid().ToString("N");
        email ??= "deletion-" + id + "@example.test";
        var user = new ApplicationUser
        {
            Id = id, UserName = email, Email = email, EmailConfirmed = true, FullName = "Test teammate " + id
        };
        RequireSuccess(await users.CreateAsync(user, Password));
        return user;
    }

    private async Task<Scenario> SeedProjectAsync(
        bool creatorIsDeparting = false,
        ProjectTaskStatus? taskStatus = null,
        string coassigneeState = "none")
    {
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var departing = await CreateUserAsync(users);
        var leader = await CreateUserAsync(users);
        var creator = creatorIsDeparting ? departing : leader;
        var group = new ProjectGroup { Name = "Deletion regression group", CreatedById = creator.Id };
        var project = new Project
        {
            Group = group, Title = "Shared deletion regression project", Description = "History must survive account deletion.",
            StartDate = new DateOnly(2026, 12, 1), TargetEndDate = new DateOnly(2099, 12, 31)
        };
        var member = new ProjectMember { Project = project, UserId = departing.Id, JoinedAt = RecordedAt };
        var leaderMember = new ProjectMember { Project = project, UserId = leader.Id, IsLeader = true, JoinedAt = RecordedAt };
        db.ProjectMembers.AddRange(member, leaderMember);
        await db.SaveChangesAsync();
        var activity = new ProjectActivity
        {
            ProjectId = project.Id, ActorMemberId = member.Id, EventType = "HistoricalTestEvent",
            Description = "Historical activity must remain unchanged.", OccurredAt = RecordedAt
        };
        db.ProjectActivities.Add(activity);

        int? taskId = null;
        if (taskStatus is ProjectTaskStatus status)
        {
            var task = new ProjectTask
            {
                ProjectId = project.Id, Title = "Task responsibility", Deadline = RecordedAt.AddDays(5), Status = status,
                ApprovedAt = status == ProjectTaskStatus.Done ? RecordedAt.AddDays(3) : null,
                ApprovedByMemberId = status == ProjectTaskStatus.Done ? leaderMember.Id : null
            };
            db.ProjectTasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
            db.TaskAssignments.Add(new TaskAssignment
            {
                ProjectId = project.Id, ProjectTaskId = task.Id, ProjectMemberId = member.Id,
                AssignedAt = RecordedAt, CompletedAt = status == ProjectTaskStatus.Done ? RecordedAt.AddDays(2) : null
            });
            if (coassigneeState != "none")
            {
                var teammate = await CreateUserAsync(users);
                var teammateMember = new ProjectMember
                {
                    ProjectId = project.Id, UserId = teammate.Id, JoinedAt = RecordedAt,
                    RemovedAt = coassigneeState == "removed" ? RecordedAt.AddDays(1) : null
                };
                db.ProjectMembers.Add(teammateMember);
                await db.SaveChangesAsync();
                var assignedTaskId = task.Id;
                if (coassigneeState == "different-task")
                {
                    var otherTask = new ProjectTask
                    {
                        ProjectId = project.Id, Title = "Different task", Deadline = RecordedAt.AddDays(5),
                        Status = ProjectTaskStatus.NotStarted
                    };
                    db.ProjectTasks.Add(otherTask);
                    await db.SaveChangesAsync();
                    assignedTaskId = otherTask.Id;
                }
                db.TaskAssignments.Add(new TaskAssignment
                {
                    ProjectId = project.Id, ProjectTaskId = assignedTaskId, ProjectMemberId = teammateMember.Id,
                    AssignedAt = RecordedAt,
                    UnassignedAt = coassigneeState == "unassigned" ? RecordedAt.AddDays(1) : null
                });
            }
        }
        await db.SaveChangesAsync();
        return new(departing.Id, departing.Email!, leader.Id, leader.Email!, group.Id, project.Id,
            member.Id, leaderMember.Id, taskId, activity.Id);
    }

    private async Task<HistoryIds> AddHistoryAsync(Scenario seed)
    {
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var task = await db.ProjectTasks.SingleAsync(item => item.Id == seed.TaskId);
        task.ApprovedByMemberId = seed.MemberId;
        var deliverable = new Deliverable
        {
            ProjectId = seed.ProjectId, ProjectTaskId = seed.TaskId, SubmittedByMemberId = seed.MemberId,
            SubmittedAt = RecordedAt.AddDays(1), DeadlineAtSubmission = RecordedAt.AddDays(5),
            LinkUrl = "https://example.test/shared-evidence"
        };
        var invitation = NewInvitation(seed, seed.Email, sentByDeparting: false).Invitation;
        invitation.AcceptedAt = RecordedAt.AddDays(2);
        invitation.AcceptedByMemberId = seed.MemberId;
        db.Deliverables.Add(deliverable);
        db.ProjectInvitations.Add(invitation);
        db.PeerEvaluations.Add(new PeerEvaluation
        {
            ProjectId = seed.ProjectId, OpenedByMemberId = seed.MemberId,
            OpenedAt = RecordedAt.AddDays(1), ClosedAt = RecordedAt.AddDays(2)
        });
        db.PeerEvaluationSubmissions.Add(new PeerEvaluationSubmission
        {
            ProjectId = seed.ProjectId, RaterMemberId = seed.MemberId, SubmittedAt = RecordedAt.AddDays(2)
        });
        db.PeerRatings.Add(new PeerRating
        {
            ProjectId = seed.ProjectId, RaterMemberId = seed.MemberId, RatedMemberId = seed.LeaderMemberId,
            QualityOfWork = 4, Reliability = 4, Teamwork = 4, Participation = 4, Comment = "Shared evaluation history."
        });
        await db.SaveChangesAsync();
        return new(deliverable.Id, invitation.Id);
    }

    private static InvitationFixture NewInvitation(Scenario seed, string email, bool sentByDeparting)
    {
        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return new(new ProjectInvitation
        {
            ProjectId = seed.ProjectId,
            InvitedByMemberId = sentByDeparting ? seed.MemberId : seed.LeaderMemberId,
            RecipientEmail = email, TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))),
            CreatedAt = RecordedAt, ExpiresAt = FutureExpiry
        }, code);
    }

    private async Task<StoredState> ReadStoredStateAsync(Scenario seed)
    {
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == seed.UserId);
        var groupOwner = await db.ProjectGroups.Where(item => item.Id == seed.GroupId).Select(item => item.CreatedById).SingleAsync();
        var member = await db.ProjectMembers.AsNoTracking().SingleAsync(item => item.Id == seed.MemberId);
        return new(user is not null, user?.Email, user?.PasswordHash, user?.SecurityStamp, user?.ConcurrencyStamp,
            groupOwner, member.UserId, member.RemovedAt, member.IsLeader,
            await db.Users.CountAsync(),
            await db.ProjectActivities.CountAsync(item => item.ProjectId == seed.ProjectId),
            await db.ProjectInvitations.CountAsync(item => item.ProjectId == seed.ProjectId && item.RevokedAt != null),
            await db.TaskAssignments.CountAsync(item => item.ProjectId == seed.ProjectId && item.UnassignedAt != null));
    }

    private async Task AttemptActivityRewriteAsync(long activityId)
    {
        RequireGeneratedDatabaseName();
        await using var connection = new SqlConnection(databaseConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE [ProjectActivities] SET [Description] = N'Forbidden rewrite' WHERE [Id] = @id;";
        command.Parameters.Add("@id", SqlDbType.BigInt).Value = activityId;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FailBeforeUserDeletionInterceptor : SaveChangesInterceptor
    {
        public string? TargetUserId { get; set; }
        public bool WasTriggered { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (TargetUserId is not null && eventData.Context is { } db
                && db.ChangeTracker.Entries<ApplicationUser>().Any(entry =>
                    entry.State == EntityState.Deleted && entry.Entity.Id == TargetUserId))
            {
                WasTriggered = true;
                throw new DbUpdateException("Injected failure before deleting the original Identity user.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed record Scenario(
        string UserId, string Email, string LeaderUserId, string LeaderEmail,
        int GroupId, int ProjectId, int MemberId, int LeaderMemberId, int? TaskId, long ActivityId);
    private sealed record HistoryIds(int DeliverableId, int InvitationId);
    private sealed record InvitationFixture(ProjectInvitation Invitation, string Code);
    private sealed record StoredState(
        bool UserExists, string? Email, string? PasswordHash, string? SecurityStamp, string? ConcurrencyStamp,
        string GroupOwnerId, string MemberUserId, DateTimeOffset? RemovedAt, bool IsLeader,
        int UserCount, int ActivityCount, int RevokedInvitationCount, int UnassignedTaskCount);
}

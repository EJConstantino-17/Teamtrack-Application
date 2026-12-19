using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

// Opt in with TEAMTRACK_TEST_SQL_CONNECTION naming a SQL Server, with Initial Catalog
// absent or master, and permission to CREATE/DROP DATABASE. Never use an application
// catalog or an attached database file. No appsettings connection is read.
// From the application directory:
// dotnet test tests/TeamTrack.Tests/TeamTrack.Tests.csproj --filter "FullyQualifiedName~TeamTrack.Tests.GroupWorkspaceIntegrationTests"
// The fixture migrates only its own randomly named database, including an upgrade
// from actual pre-group data, and drops only the exact name it generated.
[TestFixture]
[Explicit("Requires TEAMTRACK_TEST_SQL_CONNECTION; creates and drops a uniquely named SQL Server test database.")]
[Category("SqlServerIntegration")]
[NonParallelizable]
public sealed class GroupWorkspaceIntegrationTests
{
    private const string DatabasePrefix = "TeamTrackGroupReuseTests_";
    private const string InitialMigration = "20261128223226_InitialSchema";
    private const string Password = "Groups-Test9!";
    private static readonly DateTimeOffset RecordedAt =
        new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly FailBeforeUserDeletionInterceptor failure = new();
    private ServiceProvider? provider;
    private LegacySeed legacy = null!;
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
            Assert.Ignore("Set TEAMTRACK_TEST_SQL_CONNECTION explicitly to run this SQL Server fixture.");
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
        connection.ApplicationName = "TeamTrack reusable groups integration tests";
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
                    // Match AddDefaultIdentity in Program and the migration's Identity keys.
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
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.GetService<IMigrator>().MigrateAsync(InitialMigration);
            legacy = await SeedLegacyRowsBeforeTheUpgradeAsync();
            // Use actual migrations, including the append-only activity trigger and new constraints.
            await db.Database.MigrateAsync();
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
    public async Task Migration_UpgradesLegacyDataWithoutGrantingAnUnreviewedRosterOrWideningOldInvitations()
    {
        // Arrange: the fixture inserted these rows into the real InitialSchema before upgrading.
        var groupIds = new[] { legacy.FirstGroupId, legacy.SecondGroupId };

        // Act
        var groups = await WithDbAsync(db => db.ProjectGroups.AsNoTracking()
            .Where(group => groupIds.Contains(group.Id)).ToDictionaryAsync(group => group.Id));
        var members = await WithDbAsync(db => db.GroupMembers.AsNoTracking()
            .Where(member => member.GroupId == legacy.FirstGroupId && member.RemovedAt == null).ToListAsync());
        var oldInvitation = await WithDbAsync(db => db.ProjectInvitations.AsNoTracking()
            .SingleAsync(invitation => invitation.Id == legacy.InvitationId));
        var choice = (await WithDbAsync(db => new GroupWorkspaceService(db).GetChoicesAsync(legacy.CreatorId)))
            .Single(item => item.Id == legacy.FirstGroupId);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(groups[legacy.FirstGroupId].Name, Is.EqualTo(legacy.FirstName));
            Assert.That(groups[legacy.SecondGroupId].Name, Is.EqualTo(legacy.SecondName));
            Assert.That(groups[legacy.SecondGroupId].HasLegacyNameConflict, Is.True,
                "The later duplicate must be flagged while both original groups are preserved.");
            Assert.That(groups[legacy.FirstGroupId].NormalizedName,
                Is.EqualTo(groups[legacy.SecondGroupId].NormalizedName).IgnoreCase);
            Assert.That(groups.Values.All(group => !group.RosterConfirmed), Is.True);
            Assert.That(members.Select(member => member.UserId),
                Is.EquivalentTo(new[] { legacy.CreatorId, legacy.ActiveId }));
            Assert.That(members.Single(member => member.UserId == legacy.CreatorId).IsManager, Is.True);
            Assert.That(members.Any(member => member.UserId == legacy.RemovedId || member.UserId == legacy.HistoryId), Is.False);
            Assert.That(choice.NeedsRosterReview, Is.True);
            Assert.That(choice.CanCreate, Is.False);
            Assert.That(oldInvitation.IncludeGroupMembership, Is.False);
        });
    }

    [Test]
    public async Task CreateGroupAsync_NameMatchingExcludedLegacyDuplicates_StillReturnsTheExistingGroup()
    {
        // Arrange: legacy conflicts are excluded from the new unique index, but not from validation.
        var input = GroupInput(" LEGACY\u2003TEAM ");

        // Act
        var result = await CreateGroupAsync(input, legacy.CreatorId);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(GroupStatus.DuplicateName));
            Assert.That(result.ExistingGroupId, Is.AnyOf(legacy.FirstGroupId, legacy.SecondGroupId));
            Assert.That(result.ProjectId, Is.Null);
        });
    }

    [Test]
    public async Task GetChoicesAsync_ShowsCreatedAndJoinedGroupsButNotProjectOnlyMembership()
    {
        // Arrange
        var joined = await SeedGroupAsync();
        var viewer = joined.Members[1];
        var created = await CreateGroupAsync(GroupInput("Owned " + Guid.NewGuid().ToString("N")), viewer.Id);
        Assert.That(created.Status, Is.EqualTo(GroupStatus.Success));
        var projectOnly = await SeedGroupAsync(memberCount: 1);
        await SeedProjectAsync(projectOnly, [projectOnly.Creator, viewer]);

        // Act
        var choices = await WithDbAsync(db => new GroupWorkspaceService(db).GetChoicesAsync(viewer.Id));

        // Assert
        var joinedChoice = choices.Single(choice => choice.Id == joined.Id);
        var createdChoice = choices.Single(choice => choice.Id == created.GroupId);
        Assert.Multiple(() =>
        {
            Assert.That(choices.Select(choice => choice.Id), Is.EquivalentTo(new[] { joined.Id, created.GroupId!.Value }));
            Assert.That(joinedChoice.IsCreator, Is.False);
            Assert.That(joinedChoice.IsManager, Is.False);
            Assert.That(joinedChoice.CanCreate, Is.False);
            Assert.That(createdChoice.IsCreator, Is.True);
            Assert.That(createdChoice.IsManager, Is.True);
            Assert.That(createdChoice.MemberCount, Is.EqualTo(1));
            Assert.That(choices.Any(choice => choice.Id == projectOnly.Id), Is.False);
        });
    }

    [TestCase("outsider")]
    [TestCase("removed-member")]
    [TestCase("former-creator")]
    public async Task ExistingGroupAccess_RequiresCurrentMembershipEvenWhenThePostedIdIsKnown(string actorState)
    {
        // Arrange
        var group = await SeedGroupAsync();
        TestUser actor;
        if (actorState == "former-creator")
        {
            actor = group.Creator;
            await WithDbAsync(async db =>
            {
                var rows = await db.GroupMembers.Where(member => member.GroupId == group.Id).ToListAsync();
                rows.Single(member => member.UserId == actor.Id).RemovedAt = RecordedAt.AddDays(1);
                rows.Single(member => member.UserId == actor.Id).IsManager = false;
                rows.Single(member => member.UserId == group.Members[1].Id).IsManager = true;
                await db.SaveChangesAsync();
            });
        }
        else
        {
            actor = await CreateUserAsync();
            if (actorState == "removed-member")
            {
                await AddGroupMemberAsync(group.Id, actor, RecordedAt.AddDays(1));
            }
        }
        var input = ProjectInput(group.Id);

        // Act
        var choices = await WithDbAsync(db => new GroupWorkspaceService(db).GetChoicesAsync(actor.Id));
        var details = await WithDbAsync(db => new GroupWorkspaceService(db).GetDetailsAsync(group.Id, actor.Id));
        var result = await CreateProjectAsync(input, actor.Id);

        // Assert
        var projectCount = await WithDbAsync(db => db.Projects.CountAsync(project => project.ProjectGroupId == group.Id));
        Assert.Multiple(() =>
        {
            Assert.That(choices.Any(choice => choice.Id == group.Id), Is.False);
            Assert.That(details, Is.Null);
            Assert.That(result.Status, Is.AnyOf(GroupStatus.NotFound, GroupStatus.Forbidden));
            Assert.That(projectCount, Is.Zero);
        });
    }

    [TestCase(false, false, GroupStatus.NeedsRosterReview)]
    [TestCase(true, true, GroupStatus.Archived)]
    public async Task CreateProjectAsync_UnavailableGroup_DoesNotCreateAnyProject(
        bool confirmed, bool archived, GroupStatus expected)
    {
        // Arrange
        var group = await SeedGroupAsync(confirmed: confirmed, archived: archived);

        // Act
        var result = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);

        // Assert
        var projectCount = await WithDbAsync(db => db.Projects.CountAsync(project => project.ProjectGroupId == group.Id));
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.ProjectId, Is.Null);
            Assert.That(projectCount, Is.Zero);
        });
    }

    [TestCase("Research Team", "  research   TEAM  ")]
    [TestCase("Café Team", "\tCAFÉ\u00a0\u2003TEAM\u3000")]
    public async Task CreateGroupAsync_NormalizedDuplicateForTheSameCreator_DoesNotCreateAnotherGroup(
        string firstName, string duplicateName)
    {
        // Arrange
        var creator = await CreateUserAsync();
        var first = await CreateGroupAsync(GroupInput(firstName), creator.Id);
        Assert.That(first.Status, Is.EqualTo(GroupStatus.Success));

        // Act
        var duplicate = await CreateGroupAsync(GroupInput(duplicateName), creator.Id);

        // Assert
        var groupCount = await WithDbAsync(db => db.ProjectGroups.CountAsync(group => group.CreatedById == creator.Id));
        var projectCount = await WithDbAsync(db => db.Projects.CountAsync(project => project.ProjectGroupId == first.GroupId));
        Assert.Multiple(() =>
        {
            Assert.That(duplicate.Status, Is.EqualTo(GroupStatus.DuplicateName));
            Assert.That(duplicate.ExistingGroupId, Is.EqualTo(first.GroupId));
            Assert.That(duplicate.ProjectId, Is.Null);
            Assert.That(groupCount, Is.EqualTo(1));
            Assert.That(projectCount, Is.Zero);
        });
    }

    [TestCase("Cafe Team", "Café Team")]
    [TestCase("Team A", "Team Ａ")]
    [TestCase("Team か", "Team カ")]
    public async Task NameUniqueness_PreservesAccentWidthAndKanaDifferences(string firstName, string secondName)
    {
        // Arrange
        var creator = await CreateUserAsync();
        var first = await CreateGroupAsync(GroupInput(firstName), creator.Id);
        Assert.That(first.Status, Is.EqualTo(GroupStatus.Success));

        // Act
        var second = await CreateGroupAsync(GroupInput(secondName), creator.Id);

        // Assert
        var names = await WithDbAsync(db => db.ProjectGroups.Where(group => group.CreatedById == creator.Id)
            .Select(group => group.Name).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(second.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(second.GroupId, Is.Not.EqualTo(first.GroupId));
            Assert.That(names, Is.EquivalentTo(new[] { firstName, secondName }));
        });
    }

    [Test]
    public async Task CreateGroupAsync_UnrelatedCreator_CanReuseANameWithoutJoiningTheOtherGroup()
    {
        // Arrange
        var firstCreator = await CreateUserAsync();
        var secondCreator = await CreateUserAsync();
        var first = await CreateGroupAsync(GroupInput("Shared label"), firstCreator.Id);
        Assert.That(first.Status, Is.EqualTo(GroupStatus.Success));

        // Act
        var second = await CreateGroupAsync(GroupInput("Shared label"), secondCreator.Id);

        // Assert
        var choices = await WithDbAsync(db => new GroupWorkspaceService(db).GetChoicesAsync(secondCreator.Id));
        Assert.Multiple(() =>
        {
            Assert.That(second.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(second.GroupId, Is.Not.EqualTo(first.GroupId));
            Assert.That(choices.Select(choice => choice.Id), Is.EqualTo(new[] { second.GroupId!.Value }));
        });
    }

    [Test]
    public async Task CreateGroupAsync_NameOfAJoinedGroup_RequiresExplicitSeparateGroupConfirmation()
    {
        // Arrange
        var joined = await SeedGroupAsync(name: "Joined team");
        var creator = joined.Members[1];
        var input = GroupInput("  JOINED\u00a0TEAM ");

        // Act
        var unconfirmed = await CreateGroupAsync(input, creator.Id);
        var countBeforeConfirmation = await WithDbAsync(db => db.ProjectGroups.CountAsync(group => group.CreatedById == creator.Id));
        input.ConfirmSeparateGroup = true;
        var confirmed = await CreateGroupAsync(input, creator.Id);

        // Assert
        var roster = await WithDbAsync(db => db.GroupMembers.Where(member => member.GroupId == confirmed.GroupId)
            .Select(member => member.UserId).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(unconfirmed.Status, Is.EqualTo(GroupStatus.ConfirmSeparateGroup));
            Assert.That(unconfirmed.ExistingGroupId, Is.EqualTo(joined.Id));
            Assert.That(countBeforeConfirmation, Is.Zero);
            Assert.That(confirmed.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(confirmed.GroupId, Is.Not.EqualTo(joined.Id));
            Assert.That(roster, Is.EqualTo(new[] { creator.Id }));
        });
    }

    [Test]
    public async Task DatabaseConstraint_RejectsAnUncheckedDuplicateNameForTheSameCreator()
    {
        // Arrange
        var group = await SeedGroupAsync(name: "Unique name");

        // Act: bypass the service to verify the SQL index also protects concurrent writers.
        var exception = Assert.ThrowsAsync<DbUpdateException>(async () => await WithDbAsync(async db =>
        {
            db.ProjectGroups.Add(new ProjectGroup
            {
                Name = "  UNIQUE\u2003NAME ", CreatedById = group.Creator.Id, RosterConfirmed = true
            });
            await db.SaveChangesAsync();
        }));

        // Assert
        var count = await WithDbAsync(db => db.ProjectGroups.CountAsync(item => item.CreatedById == group.Creator.Id));
        Assert.Multiple(() =>
        {
            Assert.That(exception!.InnerException, Is.TypeOf<SqlException>());
            Assert.That(((SqlException)exception.InnerException!).Number, Is.AnyOf(2601, 2627));
            Assert.That(count, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task CreateProjectAsync_SnapshotsTheCurrentGroupWithoutRestoringOldMembershipOrLeadership()
    {
        // Arrange
        var group = await SeedGroupAsync(memberCount: 3, name: "Canonical group name");
        var requester = group.Members[1];
        var previouslyRemovedFromProject = group.Members[2];
        var formerGroupMember = await CreateUserAsync();
        await AddGroupMemberAsync(group.Id, formerGroupMember, RecordedAt.AddDays(1));
        var oldProject = await SeedProjectAsync(group, [.. group.Members, formerGroupMember]);
        await WithDbAsync(async db =>
        {
            var oldMember = await db.ProjectMembers.SingleAsync(member =>
                member.Id == oldProject.MemberIds[previouslyRemovedFromProject.Id]);
            oldMember.RemovedAt = RecordedAt.AddDays(2);
            await db.SaveChangesAsync();
        });
        var transfer = await WithDbAsync(db => new GroupWorkspaceService(db)
            .TransferManagementAsync(group.Id, requester.Id, group.Creator.Id));
        Assert.That(transfer.Succeeded, Is.True);
        var input = ProjectInput(group.Id);

        // Act
        var result = await CreateProjectAsync(input, requester.Id);

        // Assert
        Assert.That(result.Status, Is.EqualTo(GroupStatus.Success));
        var newMembers = await WithDbAsync(db => db.ProjectMembers.AsNoTracking()
            .Where(member => member.ProjectId == result.ProjectId).ToListAsync());
        var oldMembers = await WithDbAsync(db => db.ProjectMembers.AsNoTracking()
            .Where(member => member.ProjectId == oldProject.Id).ToDictionaryAsync(member => member.UserId));
        var storedName = await WithDbAsync(db => db.ProjectGroups.Where(item => item.Id == group.Id)
            .Select(item => item.Name).SingleAsync());
        Assert.Multiple(() =>
        {
            Assert.That(newMembers.Select(member => member.UserId), Is.EquivalentTo(group.Members.Select(member => member.Id)));
            Assert.That(newMembers.Select(member => member.UserId).Distinct().Count(), Is.EqualTo(3));
            Assert.That(newMembers.Where(member => member.IsLeader).Select(member => member.UserId), Is.EqualTo(new[] { requester.Id }));
            Assert.That(newMembers.All(member => member.RemovedAt is null), Is.True);
            Assert.That(oldMembers[group.Creator.Id].IsLeader, Is.True);
            Assert.That(oldMembers[requester.Id].IsLeader, Is.False);
            Assert.That(oldMembers[previouslyRemovedFromProject.Id].RemovedAt, Is.EqualTo(RecordedAt.AddDays(2)));
            Assert.That(oldMembers[formerGroupMember.Id].RemovedAt, Is.Null);
            Assert.That(oldMembers.Values.Select(member => member.Id), Is.EquivalentTo(oldProject.MemberIds.Values));
            Assert.That(storedName, Is.EqualTo("Canonical group name"));
        });
    }

    [Test]
    public async Task GetDetailsAsync_ListsOnlyProjectsTheViewerStillBelongsTo()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var viewer = group.Members[1];
        var accessible = await SeedProjectAsync(group);
        var privateProject = await SeedProjectAsync(group, [group.Creator]);
        var removedProject = await SeedProjectAsync(group);
        await WithDbAsync(async db =>
        {
            (await db.ProjectMembers.SingleAsync(member => member.Id == removedProject.MemberIds[viewer.Id]))
                .RemovedAt = RecordedAt.AddDays(1);
            await db.SaveChangesAsync();
        });

        // Act
        var details = await WithDbAsync(db => new GroupWorkspaceService(db).GetDetailsAsync(group.Id, viewer.Id));

        // Assert
        Assert.That(details, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(details!.Projects.Select(project => project.Id), Is.EqualTo(new[] { accessible.Id }));
            Assert.That(details.Projects.Any(project => project.Id == privateProject.Id || project.Id == removedProject.Id), Is.False);
            Assert.That(details.Group.CanCreate, Is.False);
        });
    }

    [Test]
    public async Task ConfirmRosterAsync_ExplicitSubsetControlsFutureProjectsWithoutChangingOldParticipants()
    {
        // Arrange
        var group = await SeedGroupAsync(memberCount: 3, confirmed: false);
        var oldProject = await SeedProjectAsync(group);
        var selectedIds = new[] { group.Creator.Id, group.Members[1].Id };
        var blockedBeforeReview = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);

        // Act
        var confirmation = await WithDbAsync(db => new GroupWorkspaceService(db)
            .ConfirmRosterAsync(group.Id, selectedIds, group.Creator.Id));
        var created = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);

        // Assert
        var activeRoster = await WithDbAsync(db => db.GroupMembers.Where(member => member.GroupId == group.Id && member.RemovedAt == null)
            .Select(member => member.UserId).ToListAsync());
        var newMembers = await WithDbAsync(db => db.ProjectMembers.Where(member => member.ProjectId == created.ProjectId)
            .Select(member => member.UserId).ToListAsync());
        var oldMembers = await WithDbAsync(db => db.ProjectMembers.AsNoTracking().Where(member => member.ProjectId == oldProject.Id).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(blockedBeforeReview.Status, Is.EqualTo(GroupStatus.NeedsRosterReview));
            Assert.That(confirmation.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(created.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(activeRoster, Is.EquivalentTo(selectedIds));
            Assert.That(newMembers, Is.EquivalentTo(selectedIds));
            Assert.That(oldMembers.Select(member => member.UserId), Is.EquivalentTo(group.Members.Select(member => member.Id)));
            Assert.That(oldMembers.All(member => member.RemovedAt is null), Is.True);
        });
    }

    [TestCase("nonmanager")]
    [TestCase("omit-manager")]
    [TestCase("outside-candidate")]
    public async Task ConfirmRosterAsync_UnauthorizedOrInvalidSelection_LeavesTheRosterUnconfirmed(string invalidCase)
    {
        // Arrange
        var group = await SeedGroupAsync(memberCount: 3, confirmed: false);
        var caller = invalidCase == "nonmanager" ? group.Members[1] : group.Creator;
        var selected = group.Members.Select(member => member.Id).ToList();
        if (invalidCase == "omit-manager") selected.Remove(group.Creator.Id);
        if (invalidCase == "outside-candidate") selected.Add((await CreateUserAsync()).Id);

        // Act
        var result = await WithDbAsync(db => new GroupWorkspaceService(db)
            .ConfirmRosterAsync(group.Id, selected, caller.Id));

        // Assert
        var confirmed = await WithDbAsync(db => db.ProjectGroups.Where(item => item.Id == group.Id).Select(item => item.RosterConfirmed).SingleAsync());
        var roster = await WithDbAsync(db => db.GroupMembers.AsNoTracking().Where(member => member.GroupId == group.Id).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.Not.EqualTo(GroupStatus.Success));
            Assert.That(confirmed, Is.False);
            Assert.That(roster.Select(member => member.UserId), Is.EquivalentTo(group.Members.Select(member => member.Id)));
            Assert.That(roster.All(member => member.RemovedAt is null), Is.True);
        });
    }

    [TestCase(12, GroupStatus.Success)]
    [TestCase(13, GroupStatus.Full)]
    public async Task CreateProjectAsync_CapacityBoundary_IncludesEveryoneOrCreatesNothing(int memberCount, GroupStatus expected)
    {
        // Arrange
        var group = await SeedGroupAsync(memberCount: memberCount);

        // Act
        var result = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);

        // Assert
        var projects = await WithDbAsync(db => db.Projects.Where(project => project.ProjectGroupId == group.Id).Select(project => project.Id).ToListAsync());
        var memberIds = await WithDbAsync(db => db.ProjectMembers.Where(member => member.Project.ProjectGroupId == group.Id)
            .Select(member => member.UserId).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(projects.Count, Is.EqualTo(expected == GroupStatus.Success ? 1 : 0));
            Assert.That(memberIds, Is.EquivalentTo(expected == GroupStatus.Success
                ? group.Members.Select(member => member.Id) : Enumerable.Empty<string>()));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GroupDeparture_EndsProjectAccessAndKeepsOnlyGroupHistory(bool leaveVoluntarily)
    {
        // Arrange
        var group = await SeedGroupAsync();
        var departing = group.Members[1];
        var oldProject = await SeedProjectAsync(group, leaderId: departing.Id);
        var archived = await SeedProjectAsync(group);
        await WithDbAsync(db => db.Projects.Where(p => p.Id == archived.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.ArchivedAt, RecordedAt)));
        var otherGroup = await SeedGroupAsync();
        var unrelated = await SeedProjectAsync(otherGroup, [otherGroup.Creator, departing]);

        // Act
        var departure = await WithDbAsync(db => leaveVoluntarily
            ? new GroupWorkspaceService(db).LeaveAsync(group.Id, departing.Id)
            : new GroupWorkspaceService(db).RemoveMemberAsync(group.Id, departing.Id, group.Creator.Id));
        var next = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);
        var attemptedReuse = await CreateProjectAsync(ProjectInput(group.Id), departing.Id);

        // Assert
        var oldMember = await WithDbAsync(db => db.ProjectMembers.AsNoTracking().SingleAsync(member => member.Id == oldProject.MemberIds[departing.Id]));
        var groupMember = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(member => member.GroupId == group.Id && member.UserId == departing.Id));
        var nextMembers = await WithDbAsync(db => db.ProjectMembers.Where(member => member.ProjectId == next.ProjectId).Select(member => member.UserId).ToListAsync());
        var tracks = await WithDbAsync(db => new GroupWorkspaceService(db).GetTracksAsync(departing.Id));
        var history = await WithDbAsync(db => new GroupWorkspaceService(db).GetFormerGroupsAsync(departing.Id));
        var leader = await WithDbAsync(db => db.ProjectMembers.SingleAsync(m => m.ProjectId == oldProject.Id && m.IsLeader));
        var details = await WithDbAsync(db => new GroupWorkspaceService(db).GetDetailsAsync(group.Id, departing.Id));
        Assert.Multiple(() =>
        {
            Assert.That(departure.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(next.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(groupMember.RemovedAt, Is.Not.Null);
            Assert.That(oldMember.RemovedAt, Is.EqualTo(groupMember.RemovedAt));
            Assert.That(oldMember.IsLeader, Is.False);
            Assert.That(leader.UserId, Is.EqualTo(group.Creator.Id));
            Assert.That(tracks.SelectMany(t => t.Projects).Select(p => p.Id), Is.EqualTo(new[] { unrelated.Id }));
            Assert.That(tracks.Any(t => t.Id == group.Id), Is.False);
            Assert.That(history.Select(g => g.Id), Is.EqualTo(new[] { group.Id }));
            Assert.That(details, Is.Null);
            Assert.That(nextMembers, Is.EqualTo(new[] { group.Creator.Id }));
            Assert.That(attemptedReuse.Status, Is.AnyOf(GroupStatus.NotFound, GroupStatus.Forbidden));
        });
    }

    [TestCase("evaluation")]
    [TestCase("assignment")]
    [TestCase("leadership")]
    public async Task GroupDeparture_WhenOneProjectBlocksRemoval_PreservesAllMemberships(string blocker)
    {
        var group = await SeedGroupAsync();
        var member = group.Members[1];
        await SeedProjectAsync(group);
        var project = blocker == "leadership"
            ? await SeedProjectAsync(group, [member], member.Id)
            : await SeedProjectAsync(group);
        await WithDbAsync(async db =>
        {
            if (blocker == "evaluation")
                db.PeerEvaluations.Add(new PeerEvaluation
                {
                    ProjectId = project.Id, OpenedByMemberId = project.MemberIds[group.Creator.Id], OpenedAt = RecordedAt
                });
            if (blocker == "assignment")
                db.TaskAssignments.Add(new TaskAssignment
                {
                    ProjectId = project.Id, ProjectMemberId = project.MemberIds[member.Id], AssignedAt = RecordedAt,
                    Task = new ProjectTask { ProjectId = project.Id, Title = "Open task", Deadline = RecordedAt.AddDays(1) }
                });
            await db.SaveChangesAsync();
        });

        var result = await WithDbAsync(db => new GroupWorkspaceService(db).LeaveAsync(group.Id, member.Id));
        var details = await WithDbAsync(db => new GroupWorkspaceService(db).GetDetailsAsync(group.Id, member.Id));
        Assert.That(result.Status, Is.EqualTo(blocker == "leadership" ? GroupStatus.TransferRequired : GroupStatus.Conflict));
        Assert.That(details!.Projects, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ProjectRemoval_RequiresProjectLeadershipAndKeepsGroupAndSiblingAccess()
    {
        var group = await SeedGroupAsync(3);
        var target = group.Members[1];
        var project = await SeedProjectAsync(group);
        var sibling = await SeedProjectAsync(group);
        Task<WorkspaceResult> RemoveAs(TestUser actor) => WithDbAsync(db => new ProjectWorkspaceService(db)
            .RemoveAsync(project.Id, project.MemberIds[target.Id], actor.Id, CancellationToken.None));

        Assert.That(await RemoveAs(group.Members[2]), Is.EqualTo(WorkspaceResult.NotFound));
        Assert.That(await RemoveAs(group.Creator), Is.EqualTo(WorkspaceResult.Success));
        var details = await WithDbAsync(db => new GroupWorkspaceService(db).GetDetailsAsync(group.Id, target.Id));
        Assert.That(details!.Projects.Select(p => p.Id), Is.EqualTo(new[] { sibling.Id }));
    }

    [TestCase("rename")]
    [TestCase("remove")]
    [TestCase("archive")]
    public async Task GroupManagement_AnOrdinaryProjectLeaderCannotPerformManagerActions(string action)
    {
        // Arrange
        var group = await SeedGroupAsync();
        var ordinaryMember = group.Members[1];
        await SeedProjectAsync(group, leaderId: ordinaryMember.Id);
        var originalName = await WithDbAsync(db => db.ProjectGroups.Where(item => item.Id == group.Id).Select(item => item.Name).SingleAsync());

        // Act
        var result = await WithDbAsync(db => action switch
        {
            "rename" => new GroupWorkspaceService(db).RenameAsync(group.Id, "Unauthorized rename", ordinaryMember.Id),
            "remove" => new GroupWorkspaceService(db).RemoveMemberAsync(group.Id, group.Creator.Id, ordinaryMember.Id),
            "archive" => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, true, ordinaryMember.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        });

        // Assert
        var stored = await WithDbAsync(db => db.ProjectGroups.AsNoTracking().SingleAsync(item => item.Id == group.Id));
        var activeMembers = await WithDbAsync(db => db.GroupMembers.CountAsync(member => member.GroupId == group.Id && member.RemovedAt == null));
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(GroupStatus.Forbidden));
            Assert.That(stored.Name, Is.EqualTo(originalName));
            Assert.That(stored.ArchivedAt, Is.Null);
            Assert.That(activeMembers, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task TransferManagementAsync_ChangesGroupAuthorityWithoutChangingCreatorOrProjectLeadership()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var successor = group.Members[1];
        var project = await SeedProjectAsync(group);

        // Act
        var transfer = await WithDbAsync(db => new GroupWorkspaceService(db)
            .TransferManagementAsync(group.Id, successor.Id, group.Creator.Id));
        var oldManagerAttempt = await WithDbAsync(db => new GroupWorkspaceService(db)
            .RenameAsync(group.Id, "Old manager attempt", group.Creator.Id));
        var newManagerRename = await WithDbAsync(db => new GroupWorkspaceService(db)
            .RenameAsync(group.Id, "  Renamed\u2003 team ", successor.Id));

        // Assert
        var stored = await WithDbAsync(db => db.ProjectGroups.AsNoTracking().SingleAsync(item => item.Id == group.Id));
        var managers = await WithDbAsync(db => db.GroupMembers.Where(member => member.GroupId == group.Id && member.IsManager && member.RemovedAt == null)
            .Select(member => member.UserId).ToListAsync());
        var projectLeaders = await WithDbAsync(db => db.ProjectMembers.Where(member => member.ProjectId == project.Id && member.IsLeader)
            .Select(member => member.UserId).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(transfer.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(oldManagerAttempt.Status, Is.EqualTo(GroupStatus.Forbidden));
            Assert.That(newManagerRename.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(stored.CreatedById, Is.EqualTo(group.Creator.Id));
            Assert.That(stored.Name, Is.EqualTo("Renamed team"));
            Assert.That(managers, Is.EqualTo(new[] { successor.Id }));
            Assert.That(projectLeaders, Is.EqualTo(new[] { group.Creator.Id }));
        });
    }

    [Test]
    public async Task LeaveAsync_LastManagerOfASharedGroup_MustTransferManagementFirst()
    {
        // Arrange
        var group = await SeedGroupAsync();

        // Act
        var result = await WithDbAsync(db => new GroupWorkspaceService(db).LeaveAsync(group.Id, group.Creator.Id));

        // Assert
        var manager = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(member => member.GroupId == group.Id && member.UserId == group.Creator.Id));
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(GroupStatus.TransferRequired));
            Assert.That(manager.RemovedAt, Is.Null);
            Assert.That(manager.IsManager, Is.True);
        });
    }

    [Test]
    public async Task CreateProjectAsync_RejectsYesterdayAndAcceptsToday()
    {
        var group = await SeedGroupAsync();
        var input = ProjectInput(group.Id);
        input.TargetEndDate = CreateProjectInput.Today;
        input.StartDate = CreateProjectInput.Today.AddDays(-1);
        var past = await CreateProjectAsync(input, group.Creator.Id);
        Assert.That(past.Status, Is.EqualTo(GroupStatus.InvalidInput));
        input.StartDate = input.TargetEndDate;
        var today = await CreateProjectAsync(input, group.Creator.Id);
        Assert.That(today.Succeeded, Is.True, today.Message);
    }

    [Test]
    public async Task ArchiveAndRestore_RequiresAllProjectsClosedAndNeverReopensThem()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var existing = await SeedProjectAsync(group, [group.Creator]);
        var another = await SeedProjectAsync(group);

        // Act
        var refused = await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, true, group.Creator.Id));
        var closed = await WithDbAsync(db => new ProjectWorkspaceService(db).CloseAsync(existing.Id, false, group.Creator.Id, CancellationToken.None));
        var stillRefused = await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, true, group.Creator.Id));
        var archivedProject = await WithDbAsync(db => new ProjectWorkspaceService(db).CloseAsync(another.Id, true, group.Creator.Id, CancellationToken.None));
        var archived = await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, true, group.Creator.Id));
        var blocked = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);
        var restored = await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, false, group.Creator.Id));
        var created = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);

        // Assert
        var completed = await WithDbAsync(db => db.Projects.AsNoTracking().SingleAsync(project => project.Id == existing.Id));
        var oldArchive = await WithDbAsync(db => db.Projects.AsNoTracking().SingleAsync(project => project.Id == another.Id));
        Assert.Multiple(() =>
        {
            Assert.That(refused.Status, Is.EqualTo(GroupStatus.ActiveProjects));
            Assert.That(stillRefused.Status, Is.EqualTo(GroupStatus.ActiveProjects));
            Assert.That(closed, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(archivedProject, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(archived.Succeeded, Is.True);
            Assert.That(blocked.Status, Is.EqualTo(GroupStatus.Archived));
            Assert.That(restored.Succeeded, Is.True);
            Assert.That(created.Succeeded, Is.True);
            Assert.That(completed.CompletedAt, Is.Not.Null);
            Assert.That(completed.ArchivedAt, Is.Null);
            Assert.That(oldArchive.ArchivedAt, Is.Not.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvitationScope_AddsOnlyTheScopesDisclosedAndNeverOldSiblingProjects(bool includeGroup)
    {
        // Arrange: the false branch calls the original InviteAsync signature without the new flag.
        var group = await SeedGroupAsync();
        var invitedProject = await SeedProjectAsync(group);
        var oldSibling = await SeedProjectAsync(group);
        var recipient = await CreateUserAsync();
        var invitation = await InviteAsync(invitedProject.Id, group.Creator, recipient, includeGroup);
        Assert.That(invitation.Result, Is.EqualTo(WorkspaceResult.Success));
        var allowedByProjectLink = await WithDbAsync(db => new ProjectWorkspaceService(db)
            .IsProjectOnlyInvitationAsync(invitation.Code, CancellationToken.None));
        Assert.That(allowedByProjectLink, Is.EqualTo(!includeGroup));
        var preview = await WithDbAsync(db => new ProjectWorkspaceService(db).PreviewAsync(
            invitation.Code, recipient.Id, recipient.Email, CancellationToken.None));

        // Act
        var acceptance = await AcceptAsync(invitation.Code!, recipient);
        var attemptedCreation = await CreateProjectAsync(ProjectInput(group.Id), recipient.Id);
        var futureProject = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);

        // Assert
        var membership = await WithDbAsync(db => db.ProjectMembers.AsNoTracking().SingleAsync(member =>
            member.ProjectId == invitedProject.Id && member.UserId == recipient.Id));
        var groupMember = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleOrDefaultAsync(member =>
            member.GroupId == group.Id && member.UserId == recipient.Id));
        var siblingAccess = await WithDbAsync(db => db.ProjectMembers.AnyAsync(member => member.ProjectId == oldSibling.Id && member.UserId == recipient.Id));
        Assert.Multiple(() =>
        {
            Assert.That(preview, Is.Not.Null);
            Assert.That(preview!.IncludeGroupMembership, Is.EqualTo(includeGroup));
            Assert.That(preview.CanAccept, Is.True);
            Assert.That(acceptance.Result, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(membership.RemovedAt, Is.Null);
            Assert.That(membership.IsLeader, Is.False);
            Assert.That(groupMember is not null && groupMember.RemovedAt is null, Is.EqualTo(includeGroup));
            Assert.That(groupMember?.IsManager ?? false, Is.False);
            Assert.That(siblingAccess, Is.False);
            Assert.That(attemptedCreation.Status, Is.EqualTo(includeGroup ? GroupStatus.Forbidden : GroupStatus.NotFound));
            Assert.That(futureProject.Succeeded, Is.True);
        });
        {
            var futureMembers = await WithDbAsync(db => db.ProjectMembers.AsNoTracking()
                .Where(member => member.ProjectId == futureProject.ProjectId).ToListAsync());
            Assert.Multiple(() =>
            {
                Assert.That(futureMembers.Select(member => member.UserId),
                    Is.EquivalentTo(includeGroup ? group.Members.Select(member => member.Id).Append(recipient.Id)
                        : group.Members.Select(member => member.Id)));
                Assert.That(futureMembers.Where(member => member.IsLeader).Select(member => member.UserId), Is.EqualTo(new[] { group.Creator.Id }));
            });
        }
    }

    [Test]
    public async Task InviteAsync_ProjectLeaderWithoutGroupManagement_CannotForgeGroupInclusion()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var leader = group.Members[1];
        var project = await SeedProjectAsync(group, leaderId: leader.Id);
        var recipient = await CreateUserAsync();

        // Act
        var groupInvitation = await InviteAsync(project.Id, leader, recipient, includeGroup: true);
        var projectInvitation = await InviteAsync(project.Id, leader, recipient);

        // Assert
        var storedScopes = await WithDbAsync(db => db.ProjectInvitations.Where(invitation => invitation.ProjectId == project.Id)
            .Select(invitation => invitation.IncludeGroupMembership).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(groupInvitation.Result, Is.Not.EqualTo(WorkspaceResult.Success));
            Assert.That(groupInvitation.Code, Is.Null);
            Assert.That(projectInvitation.Result, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(storedScopes, Is.EqualTo(new[] { false }));
        });
    }

    [Test]
    public async Task ProjectOnlyAcceptance_InAnUnconfirmedGroup_DoesNotBecomeALegacyRosterCandidate()
    {
        // Arrange: these persisted candidates represent a legacy roster awaiting review.
        var group = await SeedGroupAsync(confirmed: false);
        var project = await SeedProjectAsync(group);
        var recipient = await CreateUserAsync();
        var invitation = await InviteAsync(project.Id, group.Creator, recipient);
        Assert.That(invitation.Result, Is.EqualTo(WorkspaceResult.Success));

        // Act
        var acceptance = await AcceptAsync(invitation.Code!, recipient);
        var recipientChoices = await WithDbAsync(db => new GroupWorkspaceService(db).GetChoicesAsync(recipient.Id));
        var managerChoice = (await WithDbAsync(db => new GroupWorkspaceService(db).GetChoicesAsync(group.Creator.Id)))
            .Single(choice => choice.Id == group.Id);
        var unauthorizedCreation = await CreateProjectAsync(ProjectInput(group.Id), recipient.Id);
        var originalCandidates = group.Members.Select(member => member.Id).ToArray();
        var forgedConfirmation = await WithDbAsync(db => new GroupWorkspaceService(db).ConfirmRosterAsync(
            group.Id, originalCandidates.Append(recipient.Id).ToArray(), group.Creator.Id));
        var confirmation = await WithDbAsync(db => new GroupWorkspaceService(db).ConfirmRosterAsync(
            group.Id, originalCandidates, group.Creator.Id));
        var nextProject = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);

        // Assert
        var groupMemberExists = await WithDbAsync(db => db.GroupMembers.AnyAsync(member => member.GroupId == group.Id && member.UserId == recipient.Id));
        var nextMembers = await WithDbAsync(db => db.ProjectMembers.Where(member => member.ProjectId == nextProject.ProjectId)
            .Select(member => member.UserId).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(acceptance.Result, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(recipientChoices.Any(choice => choice.Id == group.Id), Is.False);
            Assert.That(managerChoice.Members.Select(member => member.UserId), Is.EquivalentTo(originalCandidates));
            Assert.That(unauthorizedCreation.Status, Is.EqualTo(GroupStatus.NotFound));
            Assert.That(forgedConfirmation.Status, Is.EqualTo(GroupStatus.InvalidInput));
            Assert.That(confirmation.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(nextProject.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(groupMemberExists, Is.False);
            Assert.That(nextMembers, Is.EquivalentTo(originalCandidates));
        });
    }

    [TestCase("manager-transferred")]
    [TestCase("group-archived")]
    [TestCase("group-full")]
    public async Task AcceptAsync_RechecksGroupEligibilityAndDoesNotPartiallyJoinTheProject(string change)
    {
        // Arrange
        var group = await SeedGroupAsync();
        var project = await SeedProjectAsync(group);
        var recipient = await CreateUserAsync();
        var invitation = await InviteAsync(project.Id, group.Creator, recipient, includeGroup: true);
        Assert.That(invitation.Result, Is.EqualTo(WorkspaceResult.Success));
        if (change == "manager-transferred")
        {
            var transfer = await WithDbAsync(db => new GroupWorkspaceService(db)
                .TransferManagementAsync(group.Id, group.Members[1].Id, group.Creator.Id));
            Assert.That(transfer.Status, Is.EqualTo(GroupStatus.Success));
        }
        else if (change == "group-archived")
        {
            var closed = await WithDbAsync(db => new ProjectWorkspaceService(db).CloseAsync(project.Id, true, group.Creator.Id, CancellationToken.None));
            Assert.That(closed, Is.EqualTo(WorkspaceResult.Success));
            var archive = await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, true, group.Creator.Id));
            Assert.That(archive.Status, Is.EqualTo(GroupStatus.Success));
        }
        else
        {
            for (var index = group.Members.Count; index < 12; index++)
            {
                await AddGroupMemberAsync(group.Id, await CreateUserAsync());
            }
        }

        // Act
        var result = await AcceptAsync(invitation.Code!, recipient);

        // Assert
        var projectMemberExists = await WithDbAsync(db => db.ProjectMembers.AnyAsync(member => member.ProjectId == project.Id && member.UserId == recipient.Id));
        var groupMemberExists = await WithDbAsync(db => db.GroupMembers.AnyAsync(member => member.GroupId == group.Id && member.UserId == recipient.Id));
        var acceptedAt = await WithDbAsync(db => db.ProjectInvitations.Where(item => item.ProjectId == project.Id).Select(item => item.AcceptedAt).SingleAsync());
        Assert.Multiple(() =>
        {
            Assert.That(result.Result, Is.Not.EqualTo(WorkspaceResult.Success));
            Assert.That(projectMemberExists, Is.False);
            Assert.That(groupMemberExists, Is.False);
            Assert.That(acceptedAt, Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AcceptAsync_ExistingMemberOfAFullProject_CanJoinTheGroupWithoutRejoiningTheProject(bool removedGroupRow)
    {
        // Arrange
        var group = await SeedGroupAsync();
        var recipient = await CreateUserAsync();
        int? previousGroupMemberId = null;
        if (removedGroupRow)
        {
            await AddGroupMemberAsync(group.Id, recipient, DateTimeOffset.UtcNow.AddDays(-1));
            previousGroupMemberId = await WithDbAsync(db => db.GroupMembers.Where(member => member.GroupId == group.Id && member.UserId == recipient.Id)
                .Select(member => member.Id).SingleAsync());
        }
        var projectRoster = new List<TestUser>(group.Members) { recipient };
        while (projectRoster.Count < 12) projectRoster.Add(await CreateUserAsync());
        var project = await SeedProjectAsync(group, projectRoster);
        var invitation = await InviteAsync(project.Id, group.Creator, recipient, includeGroup: true);
        Assert.That(invitation.Result, Is.EqualTo(WorkspaceResult.Success));
        var preview = await WithDbAsync(db => new ProjectWorkspaceService(db).PreviewAsync(
            invitation.Code, recipient.Id, recipient.Email, CancellationToken.None));

        // Act
        var accepted = await AcceptAsync(invitation.Code!, recipient);
        var repeated = await AcceptAsync(invitation.Code!, recipient);

        // Assert
        var projectMember = await WithDbAsync(db => db.ProjectMembers.AsNoTracking().SingleAsync(member =>
            member.ProjectId == project.Id && member.UserId == recipient.Id));
        var groupMember = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(member =>
            member.GroupId == group.Id && member.UserId == recipient.Id));
        var projectMemberCount = await WithDbAsync(db => db.ProjectMembers.CountAsync(member => member.ProjectId == project.Id && member.RemovedAt == null));
        var events = await WithDbAsync(db => db.ProjectActivities.Where(activity => activity.ProjectId == project.Id
            && activity.ActorMemberId == projectMember.Id).Select(activity => activity.EventType).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(preview?.CanAccept, Is.True);
            Assert.That(accepted.Result, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(repeated.Result, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(projectMember.Id, Is.EqualTo(project.MemberIds[recipient.Id]));
            Assert.That(projectMember.JoinedAt, Is.EqualTo(RecordedAt));
            Assert.That(projectMember.IsLeader, Is.False);
            Assert.That(projectMemberCount, Is.EqualTo(12));
            Assert.That(groupMember.RemovedAt, Is.Null);
            Assert.That(groupMember.IsManager, Is.False);
            if (removedGroupRow) Assert.That(groupMember.Id, Is.EqualTo(previousGroupMemberId));
            Assert.That(events.Count(kind => kind == "MemberAdded"), Is.Zero);
            Assert.That(events.Count(kind => kind == "GroupMembershipAccepted"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AcceptAsync_ExistingMemberOfAFullGroup_CanJoinTheProjectWithoutConsumingAnotherGroupSeat()
    {
        // Arrange
        var group = await SeedGroupAsync(memberCount: 12);
        var recipient = group.Members[^1];
        var project = await SeedProjectAsync(group, [group.Creator]);
        var invitation = await InviteAsync(project.Id, group.Creator, recipient, includeGroup: true);
        Assert.That(invitation.Result, Is.EqualTo(WorkspaceResult.Success));

        // Act
        var result = await AcceptAsync(invitation.Code!, recipient);

        // Assert
        var activeCount = await WithDbAsync(db => db.GroupMembers.CountAsync(member => member.GroupId == group.Id && member.RemovedAt == null));
        var groupMember = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(member => member.GroupId == group.Id && member.UserId == recipient.Id));
        var projectMemberExists = await WithDbAsync(db => db.ProjectMembers.AnyAsync(member => member.ProjectId == project.Id
            && member.UserId == recipient.Id && member.RemovedAt == null));
        Assert.Multiple(() =>
        {
            Assert.That(result.Result, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(activeCount, Is.EqualTo(12));
            Assert.That(groupMember.JoinedAt, Is.EqualTo(RecordedAt));
            Assert.That(projectMemberExists, Is.True);
        });
    }

    [Test]
    public async Task AcceptAsync_GroupOnlyAddition_StillRespectsAnOpenProjectEvaluation()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var recipient = await CreateUserAsync();
        var project = await SeedProjectAsync(group, [.. group.Members, recipient]);
        var invitation = await InviteAsync(project.Id, group.Creator, recipient, includeGroup: true);
        Assert.That(invitation.Result, Is.EqualTo(WorkspaceResult.Success));
        await WithDbAsync(async db =>
        {
            db.PeerEvaluations.Add(new PeerEvaluation
            {
                ProjectId = project.Id, OpenedByMemberId = project.MemberIds[group.Creator.Id], OpenedAt = RecordedAt
            });
            await db.SaveChangesAsync();
        });

        // Act
        var result = await AcceptAsync(invitation.Code!, recipient);

        // Assert
        var groupMemberExists = await WithDbAsync(db => db.GroupMembers.AnyAsync(member => member.GroupId == group.Id && member.UserId == recipient.Id));
        var projectMember = await WithDbAsync(db => db.ProjectMembers.AsNoTracking().SingleAsync(member => member.Id == project.MemberIds[recipient.Id]));
        Assert.Multiple(() =>
        {
            Assert.That(result.Result, Is.EqualTo(WorkspaceResult.EvaluationOpen));
            Assert.That(groupMemberExists, Is.False);
            Assert.That(projectMember.RemovedAt, Is.Null);
            Assert.That(projectMember.JoinedAt, Is.EqualTo(RecordedAt));
        });
    }

    [Test]
    public async Task RemoveMemberAsync_RevokesOldGroupConsentButPreservesAProjectOnlyInvitation()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var recipient = group.Members[1];
        var project = await SeedProjectAsync(group, [group.Creator]);
        var groupInvitation = await InviteAsync(project.Id, group.Creator, recipient, includeGroup: true);
        var projectInvitation = await InviteAsync(project.Id, group.Creator, recipient);
        Assert.That(groupInvitation.Result, Is.EqualTo(WorkspaceResult.Success));
        Assert.That(projectInvitation.Result, Is.EqualTo(WorkspaceResult.Success));

        // Act
        var removal = await WithDbAsync(db => new GroupWorkspaceService(db).RemoveMemberAsync(group.Id, recipient.Id, group.Creator.Id));
        var oldGroupAcceptance = await AcceptAsync(groupInvitation.Code!, recipient);
        var projectAcceptance = await AcceptAsync(projectInvitation.Code!, recipient);

        // Assert
        var groupMember = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(member => member.GroupId == group.Id && member.UserId == recipient.Id));
        var invitations = await WithDbAsync(db => db.ProjectInvitations.AsNoTracking().Where(invitation => invitation.ProjectId == project.Id).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(removal.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(oldGroupAcceptance.Result, Is.Not.EqualTo(WorkspaceResult.Success));
            Assert.That(projectAcceptance.Result, Is.EqualTo(WorkspaceResult.Success));
            Assert.That(groupMember.RemovedAt, Is.Not.Null);
            Assert.That(invitations.Single(invitation => invitation.IncludeGroupMembership).RevokedAt, Is.Not.Null);
            Assert.That(invitations.Single(invitation => !invitation.IncludeGroupMembership).RevokedAt, Is.Null);
        });
    }

    [Test]
    public async Task AcceptAsync_StaleUnrevokedGroupInvitation_CannotUndoALaterRemoval()
    {
        // Arrange: retain a stale code deliberately, so this also tests the acceptance guard
        // independently of RemoveMemberAsync's normal invitation-revocation pass.
        var group = await SeedGroupAsync();
        var project = await SeedProjectAsync(group);
        var recipient = await CreateUserAsync();
        var invitation = await InviteAsync(project.Id, group.Creator, recipient, includeGroup: true);
        Assert.That(invitation.Result, Is.EqualTo(WorkspaceResult.Success));
        var issuedAt = await WithDbAsync(db => db.ProjectInvitations.Where(item => item.ProjectId == project.Id)
            .Select(item => item.CreatedAt).SingleAsync());
        var removedAt = issuedAt.AddTicks(1);
        await AddGroupMemberAsync(group.Id, recipient, removedAt);

        // Act
        var preview = await WithDbAsync(db => new ProjectWorkspaceService(db).PreviewAsync(
            invitation.Code, recipient.Id, recipient.Email, CancellationToken.None));
        var result = await AcceptAsync(invitation.Code!, recipient);

        // Assert
        var groupMember = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(member => member.GroupId == group.Id && member.UserId == recipient.Id));
        var projectMemberExists = await WithDbAsync(db => db.ProjectMembers.AnyAsync(member => member.ProjectId == project.Id && member.UserId == recipient.Id));
        var storedInvite = await WithDbAsync(db => db.ProjectInvitations.AsNoTracking().SingleAsync(item => item.ProjectId == project.Id));
        Assert.Multiple(() =>
        {
            Assert.That(preview?.CanAccept, Is.False);
            Assert.That(result.Result, Is.EqualTo(WorkspaceResult.Unavailable));
            Assert.That(groupMember.RemovedAt, Is.EqualTo(removedAt));
            Assert.That(projectMemberExists, Is.False);
            Assert.That(storedInvite.AcceptedAt, Is.Null);
            Assert.That(storedInvite.RevokedAt, Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeleteAsync_ManagerOfASharedGroup_MustTransferEvenIfTheGroupIsArchived(bool archived)
    {
        // Arrange
        var group = await SeedGroupAsync(creatorHasPassword: true, archived: archived);

        // Act
        var eligibility = await DeletionService().GetEligibilityAsync(group.Creator.Id);
        var deletion = await DeletionService().DeleteAsync(group.Creator.Id, new(true, Password));

        // Assert
        var manager = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(member => member.GroupId == group.Id && member.UserId == group.Creator.Id));
        var userExists = await WithDbAsync(db => db.Users.AnyAsync(user => user.Id == group.Creator.Id));
        Assert.Multiple(() =>
        {
            Assert.That(eligibility.CanDelete, Is.False);
            Assert.That(eligibility.Blockers.Any(blocker => blocker.Kind == AccountDeletionBlockerKind.TransferGroupManagement
                && blocker.GroupId == group.Id && blocker.ProjectId == 0), Is.True);
            Assert.That(deletion.Status, Is.EqualTo(AccountDeletionStatus.Blocked));
            Assert.That(deletion.Blockers?.Any(blocker => blocker.Kind == AccountDeletionBlockerKind.TransferGroupManagement
                && blocker.GroupId == group.Id), Is.True);
            Assert.That(userExists, Is.True);
            Assert.That(manager.RemovedAt, Is.Null);
            Assert.That(manager.IsManager, Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeleteAsync_FormerCreator_PreservesGroupHistoryAndTheSuccessorsAbilityToReuseOrRestoreTheGroup(bool archived)
    {
        // Arrange
        var group = await SeedGroupAsync(creatorHasPassword: true, archived: archived);
        var successor = group.Members[1];
        var oldProject = await SeedProjectAsync(group, leaderId: successor.Id);
        var formerCreatorGroupMemberId = await WithDbAsync(db => db.GroupMembers.Where(member => member.GroupId == group.Id && member.UserId == group.Creator.Id)
            .Select(member => member.Id).SingleAsync());
        var transfer = await WithDbAsync(db => new GroupWorkspaceService(db).TransferManagementAsync(group.Id, successor.Id, group.Creator.Id));
        Assert.That(transfer.Status, Is.EqualTo(GroupStatus.Success));

        // Act
        var deletion = await DeletionService().DeleteAsync(group.Creator.Id, new(true, Password));
        GroupOperationResult? blockedWhileArchived = null;
        GroupOperationResult? restoration = null;
        if (archived)
        {
            blockedWhileArchived = await CreateProjectAsync(ProjectInput(group.Id), successor.Id);
            restoration = await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, false, successor.Id));
        }
        var next = await CreateProjectAsync(ProjectInput(group.Id), successor.Id);

        // Assert: all references are inspected in fresh contexts after the transaction.
        Assert.That(deletion.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
        var storedGroup = await WithDbAsync(db => db.ProjectGroups.AsNoTracking().SingleAsync(item => item.Id == group.Id));
        var historyMember = await WithDbAsync(db => db.GroupMembers.AsNoTracking().Include(member => member.User)
            .SingleAsync(member => member.Id == formerCreatorGroupMemberId));
        var oldProjectMember = await WithDbAsync(db => db.ProjectMembers.AsNoTracking()
            .SingleAsync(member => member.Id == oldProject.MemberIds[group.Creator.Id]));
        var nextMembers = await WithDbAsync(db => db.ProjectMembers.AsNoTracking().Where(member => member.ProjectId == next.ProjectId).ToListAsync());
        var manager = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(member => member.GroupId == group.Id && member.UserId == successor.Id));
        var originalExists = await WithDbAsync(db => db.Users.AnyAsync(user => user.Id == group.Creator.Id));
        var replacement = await CreateUserAsync(email: group.Creator.Email);
        var replacementChoices = await WithDbAsync(db => new GroupWorkspaceService(db).GetChoicesAsync(replacement.Id));
        Assert.Multiple(() =>
        {
            Assert.That(originalExists, Is.False);
            Assert.That(storedGroup.CreatedById, Is.EqualTo(historyMember.UserId));
            Assert.That(historyMember.UserId, Is.Not.EqualTo(group.Creator.Id));
            Assert.That(historyMember.User.NormalizedUserName, Is.Null);
            Assert.That(historyMember.User.Email, Is.Null);
            Assert.That(historyMember.User.PasswordHash, Is.Null);
            Assert.That(historyMember.RemovedAt, Is.Not.Null);
            Assert.That(historyMember.IsManager, Is.False);
            Assert.That(oldProjectMember.UserId, Is.EqualTo(historyMember.UserId));
            Assert.That(oldProjectMember.RemovedAt, Is.Not.Null);
            Assert.That(manager.IsManager, Is.True);
            Assert.That(manager.RemovedAt, Is.Null);
            if (archived)
            {
                Assert.That(blockedWhileArchived?.Status, Is.EqualTo(GroupStatus.Archived));
                Assert.That(restoration?.Status, Is.EqualTo(GroupStatus.Success));
            }
            Assert.That(storedGroup.ArchivedAt, Is.Null);
            Assert.That(next.Status, Is.EqualTo(GroupStatus.Success));
            Assert.That(nextMembers.Select(member => member.UserId), Is.EqualTo(new[] { successor.Id }));
            Assert.That(nextMembers.Where(member => member.IsLeader).Select(member => member.UserId), Is.EqualTo(new[] { successor.Id }));
            Assert.That(replacement.Id, Is.Not.EqualTo(group.Creator.Id));
            Assert.That(replacementChoices, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeleteAsync_OrdinaryCurrentOrFormerGroupMember_ReparentsTheNewForeignKey(bool alreadyRemoved)
    {
        // Arrange
        var group = await SeedGroupAsync();
        var departing = group.Members[1];
        var memberId = await WithDbAsync(db => db.GroupMembers.Where(member => member.GroupId == group.Id && member.UserId == departing.Id)
            .Select(member => member.Id).SingleAsync());
        if (alreadyRemoved)
        {
            await WithDbAsync(async db =>
            {
                (await db.GroupMembers.SingleAsync(member => member.Id == memberId)).RemovedAt = RecordedAt.AddDays(1);
                await db.SaveChangesAsync();
            });
        }

        // Act
        var result = await DeletionService().DeleteAsync(departing.Id, new(true, null));

        // Assert
        var historyMember = await WithDbAsync(db => db.GroupMembers.AsNoTracking().Include(member => member.User).SingleAsync(member => member.Id == memberId));
        var storedGroup = await WithDbAsync(db => db.ProjectGroups.AsNoTracking().SingleAsync(item => item.Id == group.Id));
        var activeIds = await WithDbAsync(db => db.GroupMembers.Where(member => member.GroupId == group.Id && member.RemovedAt == null)
            .Select(member => member.UserId).ToListAsync());
        var originalExists = await WithDbAsync(db => db.Users.AnyAsync(user => user.Id == departing.Id));
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
            Assert.That(originalExists, Is.False);
            Assert.That(historyMember.UserId, Is.Not.EqualTo(departing.Id));
            Assert.That(historyMember.User.NormalizedUserName, Is.Null);
            Assert.That(historyMember.RemovedAt, Is.Not.Null);
            if (alreadyRemoved) Assert.That(historyMember.RemovedAt, Is.EqualTo(RecordedAt.AddDays(1)));
            Assert.That(historyMember.IsManager, Is.False);
            Assert.That(storedGroup.CreatedById, Is.EqualTo(group.Creator.Id));
            Assert.That(storedGroup.ArchivedAt, Is.Null);
            Assert.That(activeIds, Is.EqualTo(new[] { group.Creator.Id }));
        });
    }

    [Test]
    public async Task DeleteAsync_SoleGroupManagerWithoutProjectResponsibilities_ArchivesTheEmptyGroup()
    {
        // Arrange
        var group = await SeedGroupAsync(memberCount: 1, creatorHasPassword: true);

        // Act
        var result = await DeletionService().DeleteAsync(group.Creator.Id, new(true, Password));

        // Assert
        var storedGroup = await WithDbAsync(db => db.ProjectGroups.AsNoTracking().SingleAsync(item => item.Id == group.Id));
        var member = await WithDbAsync(db => db.GroupMembers.AsNoTracking().SingleAsync(item => item.GroupId == group.Id));
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
            Assert.That(storedGroup.ArchivedAt, Is.Not.Null);
            Assert.That(storedGroup.CreatedById, Is.EqualTo(member.UserId));
            Assert.That(member.UserId, Is.Not.EqualTo(group.Creator.Id));
            Assert.That(member.RemovedAt, Is.Not.Null);
            Assert.That(member.IsManager, Is.False);
        });
    }

    [Test]
    public async Task DeleteAsync_WhenIdentityDeletionFails_RollsBackGroupAttributionAndMembership()
    {
        // Arrange
        var group = await SeedGroupAsync(creatorHasPassword: true);
        var transfer = await WithDbAsync(db => new GroupWorkspaceService(db)
            .TransferManagementAsync(group.Id, group.Members[1].Id, group.Creator.Id));
        Assert.That(transfer.Status, Is.EqualTo(GroupStatus.Success));
        var memberId = await WithDbAsync(db => db.GroupMembers.Where(member => member.GroupId == group.Id && member.UserId == group.Creator.Id)
            .Select(member => member.Id).SingleAsync());
        var before = await ReadDeletionStateAsync(group.Id, memberId, group.Creator.Id);
        failure.TargetUserId = group.Creator.Id;

        // Act
        var result = await DeletionService().DeleteAsync(group.Creator.Id, new(true, Password));

        // Assert
        var after = await ReadDeletionStateAsync(group.Id, memberId, group.Creator.Id);
        Assert.Multiple(() =>
        {
            Assert.That(failure.WasTriggered, Is.True, "The failure must be at Identity's deletion save, after group rewiring.");
            Assert.That(result.Status, Is.EqualTo(AccountDeletionStatus.Failed));
            Assert.That(after, Is.EqualTo(before));
        });
    }

    [Test]
    public async Task CreateGroupAsync_EmptyGroupAppearsInMyTracksBeforeAnyProjectExists()
    {
        // Arrange
        var leader = await CreateUserAsync();
        var outsider = await CreateUserAsync();
        // Act
        var group = await CreateGroupAsync(GroupInput(" New   team "), leader.Id);
        var tracks = await WithDbAsync(db => new GroupWorkspaceService(db).GetTracksAsync(leader.Id));
        var outsideTracks = await WithDbAsync(db => new GroupWorkspaceService(db).GetTracksAsync(outsider.Id));
        // Assert
        Assert.That(group.Succeeded, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(group.ProjectId, Is.Null);
            Assert.That(tracks.Single().Name, Is.EqualTo("New team"));
            Assert.That(tracks.Single().Projects, Is.Empty);
            Assert.That(tracks.Single().CanCreateProject, Is.True);
            Assert.That(outsideTracks, Is.Empty);
        });
    }

    [Test]
    public async Task CreateProjectAsync_RequiresExistingGroupAndCurrentGroupLeader()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var member = group.Members[1];
        // Act
        var missing = await CreateProjectAsync(ProjectInput(), group.Creator.Id);
        var ordinary = await CreateProjectAsync(ProjectInput(group.Id), member.Id);
        var authorized = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);
        // Assert
        var count = await WithDbAsync(db => db.Projects.CountAsync(project => project.ProjectGroupId == group.Id));
        Assert.Multiple(() =>
        {
            Assert.That(missing.Status, Is.EqualTo(GroupStatus.InvalidInput));
            Assert.That(ordinary.Status, Is.EqualTo(GroupStatus.Forbidden));
            Assert.That(authorized.Succeeded, Is.True);
            Assert.That(count, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task MyTracks_GroupsByIdAndDoesNotExposePrivateSiblingProjectsOrRoster()
    {
        // Arrange
        var first = await SeedGroupAsync(memberCount: 1, name: "Same name");
        var second = await SeedGroupAsync(memberCount: 1, name: "Same name");
        var viewer = await CreateUserAsync();
        var visible = await SeedProjectAsync(first, [first.Creator, viewer]);
        var hidden = await SeedProjectAsync(first, [first.Creator]);
        var otherVisible = await SeedProjectAsync(second, [second.Creator, viewer]);
        // Act
        var tracks = await WithDbAsync(db => new GroupWorkspaceService(db).GetTracksAsync(viewer.Id));
        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(tracks.Select(track => track.Id), Is.EquivalentTo(new[] { first.Id, second.Id }));
            Assert.That(tracks.SelectMany(track => track.Projects).Select(project => project.Id), Is.EquivalentTo(new[] { visible.Id, otherVisible.Id }));
            Assert.That(tracks.SelectMany(track => track.Projects).Any(project => project.Id == hidden.Id), Is.False);
            Assert.That(tracks.All(track => track.Roster is null && !track.CanCreateProject), Is.True);
        });
    }

    [Test]
    public async Task LeaveAsync_AndDeleteAsync_LastGroupLeaderCannotAbandonAnActiveProjectOnlyTeam()
    {
        // Arrange: the only roster leader is not a participant in the active project.
        var group = await SeedGroupAsync(memberCount: 1, creatorHasPassword: true);
        var projectLeader = await CreateUserAsync();
        var project = await SeedProjectAsync(group, [projectLeader], leaderId: projectLeader.Id);
        // Act
        var leave = await WithDbAsync(db => new GroupWorkspaceService(db).LeaveAsync(group.Id, group.Creator.Id));
        var deletion = await DeletionService().DeleteAsync(group.Creator.Id, new(true, Password));
        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(leave.Status, Is.EqualTo(GroupStatus.ActiveProjects));
            Assert.That(deletion.Status, Is.EqualTo(AccountDeletionStatus.Blocked));
        });
        var stored = await WithDbAsync(db => db.ProjectGroups.AsNoTracking().SingleAsync(item => item.Id == group.Id));
        Assert.That(stored.ArchivedAt, Is.Null);
    }

    private static CreateGroupInput GroupInput(string? name) => new() { GroupName = name };

    private Task<GroupOperationResult> CreateGroupAsync(CreateGroupInput input, string userId) =>
        WithDbAsync(db => new GroupWorkspaceService(db).CreateGroupAsync(input, userId));

    private AsyncServiceScope NewScope() =>
        (provider ?? throw new InvalidOperationException("Test services are unavailable.")).CreateAsyncScope();

    private AccountDeletionService DeletionService() => new(
        (provider ?? throw new InvalidOperationException("Test services are unavailable.")).GetRequiredService<IServiceScopeFactory>(),
        NullLogger<AccountDeletionService>.Instance);

    private async Task<T> WithDbAsync<T>(Func<ApplicationDbContext, Task<T>> action)
    {
        await using var scope = NewScope();
        return await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    private async Task WithDbAsync(Func<ApplicationDbContext, Task> action)
    {
        await using var scope = NewScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    [Test]
    public async Task GroupInvite_BeforeFirstProject_IsRecipientBoundAndSingleUse()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var guest = await CreateUserAsync();
        var sent = await SendGroupInviteAsync(group, guest);
        var duplicate = await SendGroupInviteAsync(group, guest);
        var invitations = await WithDbAsync(db => new GroupWorkspaceService(db)
            .GetInvitationsAsync(guest.Id, CancellationToken.None));
        var otherInbox = await WithDbAsync(db => new GroupWorkspaceService(db)
            .GetInvitationsAsync(group.Creator.Id, CancellationToken.None));
        var invite = invitations.Single();

        // Act
        var wrongUser = await RespondToGroupAsync(invite.Id, group.Creator.Id);
        var accepted = await RespondToGroupAsync(invite.Id, guest.Id);
        var replay = await RespondToGroupAsync(invite.Id, guest.Id);

        // Assert
        Assert.That(sent.Result.Succeeded, Is.True);
        Assert.That(otherInbox, Is.Empty);
        Assert.That(sent.Email, Is.EqualTo(guest.Email));
        Assert.That(duplicate.Result.Succeeded, Is.False);
        Assert.That(wrongUser.Status, Is.EqualTo(GroupStatus.NotFound));
        Assert.That(accepted.Succeeded, Is.True);
        Assert.That(replay.Status, Is.EqualTo(GroupStatus.NotFound));
        Assert.That(await WithDbAsync(db => db.GroupMembers.AnyAsync(m => m.GroupId == group.Id
            && m.UserId == guest.Id && m.RemovedAt == null && !m.IsManager)), Is.True);
        Assert.That(await WithDbAsync(db => db.Projects.AnyAsync(p => p.ProjectGroupId == group.Id)), Is.False);
    }

    [Test]
    public async Task GroupInvite_AfterDecline_OnlyTheNewInvitationCanBeAccepted()
    {
        var group = await SeedGroupAsync();
        var guest = await CreateUserAsync();
        async Task<int> SendAndReadAsync()
        {
            var sent = await SendGroupInviteAsync(group, guest);
            Assert.That(sent.Result.Succeeded, Is.True, sent.Result.Message);
            var inbox = await WithDbAsync(db => new GroupWorkspaceService(db)
                .GetInvitationsAsync(guest.Id, CancellationToken.None));
            return inbox.Single().Id;
        }

        var first = await SendAndReadAsync();
        Assert.That((await RespondToGroupAsync(first, guest.Id, accept: false)).Succeeded, Is.True);
        var second = await SendAndReadAsync();

        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That((await RespondToGroupAsync(first, guest.Id)).Status, Is.EqualTo(GroupStatus.NotFound));
        Assert.That((await RespondToGroupAsync(second, guest.Id)).Succeeded, Is.True);
        Assert.That(await WithDbAsync(db => db.GroupMembers.AnyAsync(m =>
            m.GroupId == group.Id && m.UserId == guest.Id && m.RemovedAt == null)), Is.True);
    }

    [TestCase("decline")]
    [TestCase("archive")]
    [TestCase("transfer")]
    [TestCase("delete")]
    [TestCase("expire")]
    public async Task GroupInvite_InvalidatedInvitationDoesNotGrantAccess(string action)
    {
        // Arrange
        var group = await SeedGroupAsync();
        var guest = await CreateUserAsync();
        var sent = await SendGroupInviteAsync(group, guest);
        Assert.That(sent.Result.Succeeded, Is.True);
        var id = await WithDbAsync(db => db.GroupInvitations.Where(i => i.RecipientId == guest.Id)
            .Select(i => i.Id).SingleAsync());

        // Act
        switch (action)
        {
            case "decline":
                Assert.That((await RespondToGroupAsync(id, guest.Id, false)).Succeeded, Is.True);
                break;
            case "archive":
                await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, true, group.Creator.Id));
                await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(group.Id, false, group.Creator.Id));
                break;
            case "transfer":
                await WithDbAsync(db => new GroupWorkspaceService(db)
                    .TransferManagementAsync(group.Id, group.Members[1].Id, group.Creator.Id));
                break;
            case "delete":
                var deletion = await DeletionService().DeleteAsync(guest.Id, new(true, null));
                Assert.That(deletion.Status, Is.EqualTo(AccountDeletionStatus.Succeeded));
                break;
            case "expire":
                await WithDbAsync(db => db.GroupInvitations.Where(i => i.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresAt, DateTimeOffset.UtcNow.AddDays(-1))));
                Assert.That((await SendGroupInviteAsync(group, guest)).Result.Succeeded, Is.True);
                break;
        }
        var stale = await RespondToGroupAsync(id, guest.Id);

        // Assert
        Assert.That(stale.Status, Is.EqualTo(GroupStatus.NotFound));
        Assert.That(await WithDbAsync(db => db.GroupMembers.AnyAsync(m => m.GroupId == group.Id && m.UserId == guest.Id)), Is.False);
        var inbox = await WithDbAsync(db => new GroupWorkspaceService(db)
            .GetInvitationsAsync(guest.Id, CancellationToken.None));
        Assert.That(inbox.Any(i => i.Id == id), Is.False);
        Assert.That(inbox.Count, Is.EqualTo(action == "expire" ? 1 : 0));
    }

    [Test]
    public async Task GroupInvite_RequiresActiveManagerAndJoinsExistingAndFutureProjects()
    {
        // Arrange
        var group = await SeedGroupAsync();
        var project = await SeedProjectAsync(group);
        var guest = await CreateUserAsync();

        // Act
        var denied = await WithDbAsync(db => new GroupWorkspaceService(db)
            .InviteAsync(group.Id, group.Members[1].Id, guest.Email.ToUpperInvariant()));
        var sent = await SendGroupInviteAsync(group, guest);
        var id = await WithDbAsync(db => db.GroupInvitations.Where(i => i.RecipientId == guest.Id)
            .Select(i => i.Id).SingleAsync());
        var joined = await RespondToGroupAsync(id, guest.Id);
        var future = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);

        // Assert
        Assert.That(denied.Result.Status, Is.EqualTo(GroupStatus.Forbidden));
        Assert.That(sent.Result.Succeeded && joined.Succeeded && future.Succeeded, Is.True);
        var projects = await WithDbAsync(db => db.ProjectMembers.Where(m => m.UserId == guest.Id)
            .Select(m => m.ProjectId).ToListAsync());
        Assert.That(projects, Does.Contain(project.Id));
        Assert.That(projects, Does.Contain(future.ProjectId));
    }

    [Test]
    public async Task GroupInvite_AfterSoloProjects_GrantsAccessOnlyToEligibleProjects()
    {
        var group = await SeedGroupAsync(memberCount: 1);
        var first = await CreateProjectAsync(ProjectInput(group.Id), group.Creator.Id);
        Assert.That(first.Succeeded, Is.True);
        var guest = await CreateUserAsync();
        var sent = await SendGroupInviteAsync(group, guest);
        Assert.That(sent.Result.Succeeded, Is.True);
        var invitationId = await WithDbAsync(db => db.GroupInvitations.Where(i => i.RecipientId == guest.Id)
            .Select(i => i.Id).SingleAsync());
        var second = await SeedProjectAsync(group);
        var closed = await SeedProjectAsync(group);
        var evaluating = await SeedProjectAsync(group);
        var removed = await SeedProjectAsync(group, [group.Creator, guest]);
        await SeedProjectAsync(await SeedGroupAsync());
        await WithDbAsync(async db =>
        {
            (await db.Projects.SingleAsync(p => p.Id == closed.Id)).CompletedAt = RecordedAt;
            (await db.ProjectMembers.SingleAsync(m => m.Id == removed.MemberIds[guest.Id])).RemovedAt = RecordedAt;
            db.PeerEvaluations.Add(new PeerEvaluation
            {
                ProjectId = evaluating.Id, OpenedByMemberId = evaluating.MemberIds[group.Creator.Id], OpenedAt = RecordedAt
            });
            await db.SaveChangesAsync();
        });

        var joined = await RespondToGroupAsync(invitationId, guest.Id);

        Assert.That(joined.Succeeded, Is.True);
        var details = await WithDbAsync(db => new GroupWorkspaceService(db).GetDetailsAsync(group.Id, guest.Id));
        var memberships = await WithDbAsync(db => db.ProjectMembers
            .Where(m => m.UserId == guest.Id && m.RemovedAt == null).ToListAsync());
        Assert.That(details!.Projects.Select(p => p.Id), Is.EquivalentTo(new[] { first.ProjectId, second.Id }));
        Assert.That(memberships, Has.Count.EqualTo(2));
        Assert.That(memberships.Any(m => m.IsLeader), Is.False);
    }

    [Test]
    public async Task AddGroupMembers_OnlyLeaderCanAddEligibleMembers_SelectionIsAtomic()
    {
        // Arrange
        var group = await SeedGroupAsync(4);
        var project = await SeedProjectAsync(group, group.Members.Take(2).ToList(), group.Members[1].Id);
        var leader = group.Members[1].Id;
        var first = group.Members[2].Id;
        var second = group.Members[3].Id;
        var outsider = await CreateUserAsync();

        // Act
        var manager = await AddMembersAsync(project.Id, group.Creator.Id, [first]);
        var mixed = await AddMembersAsync(project.Id, leader, [first, outsider.Id]);
        var duplicate = await AddMembersAsync(project.Id, leader, [first, first]);
        var added = await AddMembersAsync(project.Id, leader, [first, second]);
        var replay = await AddMembersAsync(project.Id, leader, [first]);

        // Assert
        Assert.That(manager, Is.EqualTo(WorkspaceResult.NotFound));
        Assert.That(mixed, Is.EqualTo(WorkspaceResult.InvalidRoster));
        Assert.That(duplicate, Is.EqualTo(WorkspaceResult.InvalidRoster));
        Assert.That(added, Is.EqualTo(WorkspaceResult.Success));
        Assert.That(replay, Is.EqualTo(WorkspaceResult.InvalidRoster));
        var members = await WithDbAsync(db => db.ProjectMembers.Where(m => m.ProjectId == project.Id)
            .Select(m => m.UserId).ToListAsync());
        Assert.That(members, Is.EquivalentTo(group.Members.Select(m => m.Id)));
        Assert.That(await WithDbAsync(db => db.ProjectActivities.CountAsync(a =>
            a.ProjectId == project.Id && a.EventType == "MemberAdded" && a.Actor.UserId == leader)), Is.EqualTo(2));
    }

    [TestCase("completed", WorkspaceResult.ReadOnly)]
    [TestCase("archived", WorkspaceResult.ReadOnly)]
    [TestCase("evaluation", WorkspaceResult.EvaluationOpen)]
    [TestCase("removed", WorkspaceResult.InvalidRoster)]
    [TestCase("full", WorkspaceResult.Full)]
    public async Task AddGroupMembers_RechecksEligibilityBeforeSaving(string change, WorkspaceResult expected)
    {
        // Arrange
        var group = await SeedGroupAsync(3);
        var roster = group.Members.Take(2).ToList();
        if (change == "full")
            while (roster.Count < ProjectWorkspaceService.MemberLimit) roster.Add(await CreateUserAsync());
        var project = await SeedProjectAsync(group, change == "completed" ? [group.Creator] : roster);
        var candidate = group.Members[2].Id;
        if (change == "removed")
            await WithDbAsync(db => new GroupWorkspaceService(db).RemoveMemberAsync(group.Id, candidate, group.Creator.Id));
        if (change == "evaluation")
            await WithDbAsync(db => new PeerEvaluationService(db, new ProjectWorkspaceService(db))
                .SetOpenAsync(project.Id, group.Creator.Id, true, CancellationToken.None));
        if (change is "completed" or "archived")
            await WithDbAsync(db => new ProjectWorkspaceService(db)
                .CloseAsync(project.Id, change == "archived", group.Creator.Id, CancellationToken.None));

        // Act
        var result = await AddMembersAsync(project.Id, group.Creator.Id, [candidate]);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
        Assert.That(await WithDbAsync(db => db.ProjectMembers.AnyAsync(m =>
            m.ProjectId == project.Id && m.UserId == candidate)), Is.False);
    }

    private Task<(GroupOperationResult Result, string? Email)> SendGroupInviteAsync(GroupSeed group, TestUser guest) =>
        WithDbAsync(db => new GroupWorkspaceService(db).InviteAsync(group.Id, group.Creator.Id, guest.Email.ToUpperInvariant()));

    private Task<GroupOperationResult> RespondToGroupAsync(int id, string userId, bool accept = true) =>
        WithDbAsync(db => new GroupWorkspaceService(db).RespondAsync(id, userId, accept));

    private Task<WorkspaceResult> AddMembersAsync(int projectId, string leader, string[] selected) =>
        WithDbAsync(db => new ProjectWorkspaceService(db).AddGroupMembersAsync(projectId, leader, selected));

    private Task<GroupOperationResult> CreateProjectAsync(CreateProjectInput input, string userId) =>
        WithDbAsync(db => new GroupWorkspaceService(db).CreateProjectAsync(input, userId));

    private Task<(WorkspaceResult Result, string? Code)> InviteAsync(
        int projectId, TestUser sender, TestUser recipient, bool includeGroup = false) =>
        WithDbAsync(db => includeGroup
            ? new ProjectWorkspaceService(db).InviteAsync(projectId, sender.Id, recipient.Email,
                recipient.Id, CancellationToken.None, includeGroupMembership: true)
            : new ProjectWorkspaceService(db).InviteAsync(projectId, sender.Id, recipient.Email,
                recipient.Id, CancellationToken.None));

    private Task<(WorkspaceResult Result, int ProjectId)> AcceptAsync(string code, TestUser recipient) =>
        WithDbAsync(db => new ProjectWorkspaceService(db).AcceptAsync(
            code, recipient.Id, recipient.Email, CancellationToken.None));

    private async Task<TestUser> CreateUserAsync(string label = "Teammate", bool withPassword = false, string? email = null)
    {
        await using var scope = NewScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var id = Guid.NewGuid().ToString("N");
        email ??= "group-" + id + "@example.test";
        var user = new ApplicationUser
        {
            Id = id, UserName = email, Email = email, FullName = label + " " + id,
            EmailConfirmed = false
        };
        var result = withPassword ? await users.CreateAsync(user, Password) : await users.CreateAsync(user);
        Assert.That(result.Succeeded, Is.True,
            string.Join("; ", result.Errors.Select(error => error.Code + ": " + error.Description)));
        return new(user.Id, user.Email!, user.FullName);
    }

    private async Task<GroupSeed> SeedGroupAsync(
        int memberCount = 2, bool confirmed = true, bool archived = false,
        string? name = null, bool creatorHasPassword = false)
    {
        var members = new List<TestUser>();
        for (var index = 0; index < memberCount; index++)
        {
            members.Add(await CreateUserAsync(index == 0 ? "Group creator" : "Group teammate",
                withPassword: index == 0 && creatorHasPassword));
        }
        Assert.That(members, Is.Not.Empty, "SeedGroupAsync requires a creator.");
        return await WithDbAsync(async db =>
        {
            var group = new ProjectGroup
            {
                Name = name ?? "Group " + Guid.NewGuid().ToString("N"), CreatedById = members[0].Id,
                RosterConfirmed = confirmed, ArchivedAt = archived ? RecordedAt : null
            };
            db.ProjectGroups.Add(group);
            db.GroupMembers.AddRange(members.Select((user, index) => new GroupMember
            {
                Group = group, UserId = user.Id, IsManager = index == 0, JoinedAt = RecordedAt
            }));
            await db.SaveChangesAsync();
            return new GroupSeed(group.Id, members[0], members);
        });
    }

    private async Task<ProjectSeed> SeedProjectAsync(
        GroupSeed group, IReadOnlyList<TestUser>? roster = null, string? leaderId = null)
    {
        roster ??= group.Members;
        leaderId ??= group.Creator.Id;
        return await WithDbAsync(async db =>
        {
            var project = new Project
            {
                ProjectGroupId = group.Id, Title = "Existing project " + Guid.NewGuid().ToString("N"),
                Description = "Its project memberships must remain independent of the group roster.",
                StartDate = new DateOnly(2026, 12, 1), TargetEndDate = new DateOnly(2099, 12, 31)
            };
            var members = roster.Select(user => new ProjectMember
            {
                Project = project, UserId = user.Id, IsLeader = user.Id == leaderId, JoinedAt = RecordedAt
            }).ToArray();
            db.ProjectMembers.AddRange(members);
            await db.SaveChangesAsync();
            return new ProjectSeed(project.Id, members.ToDictionary(member => member.UserId, member => member.Id));
        });
    }

    private Task AddGroupMemberAsync(int groupId, TestUser user, DateTimeOffset? removedAt = null) =>
        WithDbAsync(async db =>
        {
            db.GroupMembers.Add(new GroupMember
            {
                GroupId = groupId, UserId = user.Id, JoinedAt = RecordedAt, RemovedAt = removedAt
            });
            await db.SaveChangesAsync();
        });

    private Task<GroupDeletionState> ReadDeletionStateAsync(int groupId, int memberId, string userId) =>
        WithDbAsync(async db =>
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId);
            var group = await db.ProjectGroups.AsNoTracking().SingleAsync(item => item.Id == groupId);
            var member = await db.GroupMembers.AsNoTracking().SingleAsync(item => item.Id == memberId);
            return new GroupDeletionState(user is not null, user?.PasswordHash, group.CreatedById,
                member.UserId, member.RemovedAt, member.IsManager, group.ArchivedAt, await db.Users.CountAsync());
        });

    private static CreateProjectInput ProjectInput(int? groupId = null) => new()
    {
        GroupId = groupId,
        Title = "New project " + Guid.NewGuid().ToString("N"),
        Description = "A new project with a snapshot of the current group roster.",
        StartDate = CreateProjectInput.Today, TargetEndDate = CreateProjectInput.Today.AddDays(30)
    };

    private void RequireGeneratedDatabaseName()
    {
        if (databaseNonce == Guid.Empty || databaseName != DatabasePrefix + databaseNonce.ToString("N"))
        {
            throw new InvalidOperationException("Refusing a database name not generated by this fixture.");
        }
    }

    private async Task<LegacySeed> SeedLegacyRowsBeforeTheUpgradeAsync()
    {
        RequireGeneratedDatabaseName();
        await using var connection = new SqlConnection(databaseConnectionString);
        await connection.OpenAsync();
        var creatorId = Guid.NewGuid().ToString("N");
        var activeId = Guid.NewGuid().ToString("N");
        var removedId = Guid.NewGuid().ToString("N");
        var historyId = Guid.NewGuid().ToString("N");
        foreach (var (id, history) in new[]
            { (creatorId, false), (activeId, false), (removedId, false), (historyId, true) })
        {
            var email = history ? null : "legacy-" + id + "@example.test";
            await ExecuteLegacyAsync(connection, """
                INSERT INTO [AspNetUsers]
                    ([Id], [FullName], [UserName], [NormalizedUserName], [Email], [NormalizedEmail],
                     [EmailConfirmed], [PhoneNumberConfirmed], [TwoFactorEnabled], [LockoutEnabled], [AccessFailedCount])
                VALUES (@id, @name, @email, UPPER(@email), @email, UPPER(@email), 0, 0, 0, 0, 0);
                """, new SqlParameter("@id", SqlDbType.NVarChar, 450) { Value = id },
                new SqlParameter("@name", SqlDbType.NVarChar, 150) { Value = history ? "Deleted member" : "Legacy " + id },
                new SqlParameter("@email", SqlDbType.NVarChar, 256) { Value = (object?)email ?? DBNull.Value });
        }

        var firstName = "Legacy\u00a0  Team";
        var secondName = " legacy team ";
        var firstGroup = await InsertLegacyGroupAsync(connection, creatorId, firstName);
        var secondGroup = await InsertLegacyGroupAsync(connection, creatorId, secondName);
        var projectId = await LegacyScalarAsync(connection, """
            INSERT INTO [Projects] ([ProjectGroupId], [Title], [Description], [StartDate], [TargetEndDate])
            VALUES (@group, N'Legacy project', N'Existing project history', '20261201', '20991231');
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """, new SqlParameter("@group", SqlDbType.Int) { Value = firstGroup });
        var activeMemberId = 0;
        foreach (var (id, removed) in new[] { (activeId, false), (removedId, true), (historyId, false) })
        {
            var memberId = await LegacyScalarAsync(connection, """
                INSERT INTO [ProjectMembers] ([ProjectId], [UserId], [IsLeader], [JoinedAt], [RemovedAt])
                VALUES (@project, @user, @leader, @joined, @removed);
                SELECT CAST(SCOPE_IDENTITY() AS int);
                """, new SqlParameter("@project", SqlDbType.Int) { Value = projectId },
                new SqlParameter("@user", SqlDbType.NVarChar, 450) { Value = id },
                new SqlParameter("@leader", SqlDbType.Bit) { Value = id == activeId },
                new SqlParameter("@joined", SqlDbType.DateTimeOffset) { Value = RecordedAt },
                new SqlParameter("@removed", SqlDbType.DateTimeOffset) { Value = removed ? (object)RecordedAt.AddDays(1) : DBNull.Value });
            if (id == activeId) activeMemberId = memberId;
        }
        var invitationId = await LegacyScalarAsync(connection, """
            INSERT INTO [ProjectInvitations]
                ([ProjectId], [InvitedByMemberId], [RecipientEmail], [TokenHash], [CreatedAt], [ExpiresAt])
            VALUES (@project, @member, N'legacy-recipient@example.test', @hash, @created, @expires);
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """, new SqlParameter("@project", SqlDbType.Int) { Value = projectId },
            new SqlParameter("@member", SqlDbType.Int) { Value = activeMemberId },
            new SqlParameter("@hash", SqlDbType.NVarChar, 64) { Value = new string('a', 64) },
            new SqlParameter("@created", SqlDbType.DateTimeOffset) { Value = RecordedAt },
            new SqlParameter("@expires", SqlDbType.DateTimeOffset)
                { Value = new DateTimeOffset(2099, 12, 20, 12, 0, 0, TimeSpan.Zero) });
        return new(firstGroup, secondGroup, firstName, secondName, creatorId,
            activeId, removedId, historyId, projectId, invitationId);
    }

    private static Task<int> InsertLegacyGroupAsync(SqlConnection connection, string creatorId, string name) =>
        LegacyScalarAsync(connection, """
            INSERT INTO [ProjectGroups] ([Name], [CreatedById]) VALUES (@name, @creator);
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """, new SqlParameter("@name", SqlDbType.NVarChar, 150) { Value = name },
            new SqlParameter("@creator", SqlDbType.NVarChar, 450) { Value = creatorId });

    private static async Task<int> LegacyScalarAsync(SqlConnection connection, string sql, params SqlParameter[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteLegacyAsync(SqlConnection connection, string sql, params SqlParameter[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FailBeforeUserDeletionInterceptor : SaveChangesInterceptor
    {
        public string? TargetUserId { get; set; }
        public bool WasTriggered { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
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

    private sealed record TestUser(string Id, string Email, string Name);
    private sealed record GroupSeed(int Id, TestUser Creator, IReadOnlyList<TestUser> Members);
    private sealed record ProjectSeed(int Id, IReadOnlyDictionary<string, int> MemberIds);
    private sealed record GroupDeletionState(bool UserExists, string? PasswordHash, string CreatorId,
        string MemberUserId, DateTimeOffset? RemovedAt, bool IsManager, DateTimeOffset? ArchivedAt, int UserCount);
    private sealed record LegacySeed(int FirstGroupId, int SecondGroupId, string FirstName, string SecondName,
        string CreatorId, string ActiveId, string RemovedId, string HistoryId, int ProjectId, int InvitationId);
}

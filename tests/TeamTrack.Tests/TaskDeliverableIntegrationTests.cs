using System.Data;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using TeamTrack.Controllers;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

// Explicit opt-in. This fixture never reads appsettings or opens the application database.
// TEAMTRACK_TEST_SQL_CONNECTION must name a server with CREATE/DROP DATABASE permission,
// with Initial Catalog absent or master and without AttachDBFilename. A generated database
// and generated temporary upload directory are the only resources this fixture removes.
// dotnet test tests/TeamTrack.Tests/TeamTrack.Tests.csproj --filter "FullyQualifiedName~TaskDeliverableIntegrationTests"
[TestFixture]
[Explicit("Requires TEAMTRACK_TEST_SQL_CONNECTION; creates and drops an isolated SQL Server test database.")]
[Category("SqlServerIntegration")]
[NonParallelizable]
public sealed class TaskDeliverableIntegrationTests
{
    private const string DatabasePrefix = "TeamTrackTaskDeliverableTests_";
    private const string UploadPrefix = "TeamTrackTaskDeliverableUploads_";
    private static readonly DateTimeOffset RecordedAt = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FutureDeadline = new(2099, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private readonly FailDeliverableSaveInterceptor failure = new();
    private ServiceProvider? provider;
    private Guid resourceNonce;
    private string databaseName = string.Empty;
    private string adminConnectionString = string.Empty;
    private string uploadRoot = string.Empty;
    private bool databaseCreated;

    [OneTimeSetUp]
    public async Task CreateAnIsolatedDatabaseAndUploadDirectory()
    {
        var supplied = Environment.GetEnvironmentVariable("TEAMTRACK_TEST_SQL_CONNECTION");
        if (string.IsNullOrWhiteSpace(supplied))
        {
            Assert.Ignore("Set TEAMTRACK_TEST_SQL_CONNECTION explicitly to run this SQL Server fixture.");
            return;
        }

        var connection = new SqlConnectionStringBuilder(supplied);
        Assert.Multiple(() =>
        {
            Assert.That(string.IsNullOrWhiteSpace(connection.DataSource), Is.False,
                "The test connection must explicitly name a SQL Server.");
            Assert.That(string.IsNullOrWhiteSpace(connection.AttachDBFilename), Is.True,
                "An attached application database is not accepted.");
            Assert.That(string.IsNullOrWhiteSpace(connection.InitialCatalog)
                || string.Equals(connection.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase), Is.True,
                "Initial Catalog must be absent or master; never supply the TeamTrack database.");
        });

        connection.InitialCatalog = "master";
        connection.Pooling = false;
        connection.ConnectTimeout = 15;
        connection.ApplicationName = "TeamTrack task deliverable integration tests";
        adminConnectionString = connection.ConnectionString;
        resourceNonce = Guid.NewGuid();
        databaseName = DatabasePrefix + resourceNonce.ToString("N");
        uploadRoot = Path.Combine(Path.GetTempPath(), UploadPrefix + resourceNonce.ToString("N"));
        RequireGeneratedResources();
        connection.InitialCatalog = databaseName;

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
            Directory.CreateDirectory(uploadRoot);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlServer(connection.ConnectionString).AddInterceptors(failure));
            services.AddIdentityCore<ApplicationUser>(options =>
                {
                    options.User.RequireUniqueEmail = true;
                    // Match Program's AddDefaultIdentity key length and the existing migrations.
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
            // Migrate, not EnsureCreated: exercise the real constraints and activity trigger.
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
        }
        catch
        {
            await RemoveOnlyGeneratedResources();
            throw;
        }
    }

    [SetUp]
    public void ResetFailureInjection()
    {
        failure.ProjectId = null;
        failure.ReturnProjectId = null;
        failure.WasTriggered = false;
    }

    [OneTimeTearDown]
    public async Task RemoveOnlyGeneratedResources()
    {
        if (provider is not null)
        {
            await provider.DisposeAsync();
            provider = null;
        }

        if (databaseCreated)
        {
            RequireGeneratedResources();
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

        if (!string.IsNullOrEmpty(uploadRoot) && Directory.Exists(uploadRoot))
        {
            RequireGeneratedResources();
            Directory.Delete(uploadRoot, recursive: true);
        }
    }

    [TestCase(ProjectTaskStatus.NotStarted)]
    [TestCase(ProjectTaskStatus.InProgress)]
    public async Task SubmitLink_AutomaticallyStartsWorkWithoutCompletingOrSendingTheTaskForReview(
        ProjectTaskStatus startingStatus)
    {
        // Arrange
        var seed = await SeedAsync(startingStatus);
        var input = LinkInput(seed.TaskId);
        input.LinkUrl = "  https://example.test/teamtrack/evidence  ";
        input.Notes = "  First draft for the assigned task.  ";
        var before = DateTimeOffset.UtcNow;

        // Act
        var result = await SubmitAsync(seed, seed.MemberUserId, input);

        // Assert
        var row = await WithDbAsync(db => db.Deliverables.AsNoTracking()
            .SingleAsync(item => item.ProjectId == seed.ProjectId));
        var task = await ReadTaskAsync(seed);
        var activity = await WithDbAsync(db => db.ProjectActivities.AsNoTracking()
            .SingleAsync(item => item.ProjectId == seed.ProjectId && item.EventType == "DeliverableSubmitted"));
        var completedAssignments = await WithDbAsync(db => db.TaskAssignments.CountAsync(item =>
            item.ProjectId == seed.ProjectId && item.CompletedAt != null));
        var statusChanges = await WithDbAsync(db => db.ProjectActivities.CountAsync(item =>
            item.ProjectId == seed.ProjectId && item.EventType == "TaskStatusChanged"));
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(SubmissionResult.Success));
            Assert.That(row.ProjectTaskId, Is.EqualTo(seed.TaskId));
            Assert.That(row.SubmittedByMemberId, Is.EqualTo(seed.MemberId));
            Assert.That(row.LinkUrl, Is.EqualTo("https://example.test/teamtrack/evidence"));
            Assert.That(row.Notes, Is.EqualTo("First draft for the assigned task."));
            Assert.That(row.StorageKey, Is.Null);
            Assert.That(row.DeadlineAtSubmission, Is.EqualTo(FutureDeadline));
            Assert.That(row.SubmittedAt, Is.InRange(before, DateTimeOffset.UtcNow));
            Assert.That(task.Status, Is.EqualTo(ProjectTaskStatus.InProgress));
            Assert.That(task.ApprovedAt, Is.Null);
            Assert.That(completedAssignments, Is.Zero);
            Assert.That(statusChanges, Is.EqualTo(startingStatus == ProjectTaskStatus.NotStarted ? 1 : 0),
                "The automatic start is audited once; another upload must not replay the transition.");
            Assert.That(activity.ActorMemberId, Is.EqualTo(seed.MemberId));
            Assert.That(activity.Description, Does.Contain(task.Title));
        });
    }

    [Test]
    public async Task SubmitFile_StoresExactBytesUnderAnOpaqueKeyAndPreservesASafeDownloadName()
    {
        // Arrange
        var seed = await SeedAsync();
        var bytes = Encoding.UTF8.GetBytes("TeamTrack F3 task evidence\nrevision 1\n");
        using var source = new MemoryStream(bytes);
        var input = new SubmitDeliverableInput
        {
            TaskId = seed.TaskId,
            File = new FormFile(source, 0, bytes.Length, "File", "C:\\fakepath\\evidence.txt"),
            Notes = "File submission"
        };

        // Act
        var result = await SubmitAsync(seed, seed.MemberUserId, input);

        // Assert
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = await db.Deliverables.AsNoTracking().SingleAsync(item => item.ProjectId == seed.ProjectId);
        await using var downloaded = ContributionService(db).OpenFile(row.StorageKey);
        Assert.That(downloaded, Is.Not.Null);
        using var copy = new MemoryStream();
        await downloaded!.CopyToAsync(copy);
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(SubmissionResult.Success));
            Assert.That(Guid.TryParseExact(row.StorageKey, "N", out _), Is.True);
            Assert.That(row.OriginalFileName, Is.EqualTo("evidence.txt"));
            Assert.That(row.LinkUrl, Is.Null);
            Assert.That(row.DeadlineAtSubmission, Is.EqualTo(FutureDeadline));
            Assert.That(copy.ToArray(), Is.EqualTo(bytes));
        });
        Assert.That((await ReadTaskAsync(seed)).Status, Is.EqualTo(ProjectTaskStatus.InProgress));
    }

    [TestCase(null)]
    [TestCase(0)]
    [TestCase(-1)]
    public async Task Submit_WithoutAValidTaskId_DoesNotCreateProjectLevelEvidence(int? taskId)
    {
        // Arrange
        var seed = await SeedAsync();
        var before = await ReadStateAsync(seed);

        // Act
        var result = await SubmitAsync(seed, seed.MemberUserId, LinkInput(taskId));

        // Assert
        Assert.That(result, Is.EqualTo(SubmissionResult.InvalidTask));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Submit_OutsiderOrRemovedMember_CannotUseAKnownTaskId(bool removedMember)
    {
        // Arrange
        var seed = await SeedAsync();
        var userId = seed.OutsiderUserId;
        if (removedMember)
        {
            userId = seed.MemberUserId;
            await WithDbAsync(async db =>
            {
                (await db.ProjectMembers.SingleAsync(item => item.Id == seed.MemberId)).RemovedAt = RecordedAt;
                await db.SaveChangesAsync();
            });
        }
        var before = await ReadStateAsync(seed);

        // Act
        var result = await SubmitAsync(seed, userId, LinkInput(seed.TaskId));

        // Assert
        Assert.That(result, Is.EqualTo(SubmissionResult.NotFound));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Submit_UnassignedMemberOrLeader_CannotSubmitForSomebodyElse(bool leader)
    {
        // Arrange
        var seed = await SeedAsync(assignCoMember: false);
        var before = await ReadStateAsync(seed);
        var actor = leader ? seed.LeaderUserId : seed.CoMemberUserId;

        // Act
        var result = await SubmitAsync(seed, actor, LinkInput(seed.TaskId));

        // Assert
        Assert.That(result, Is.EqualTo(SubmissionResult.InvalidTask));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Submit_PreviouslyAssignedMember_CannotUseAStaleOpenForm()
    {
        // Arrange
        var seed = await SeedAsync();
        await WithDbAsync(async db =>
        {
            var assignment = await db.TaskAssignments.SingleAsync(item =>
                item.ProjectId == seed.ProjectId && item.ProjectMemberId == seed.MemberId);
            assignment.UnassignedAt = RecordedAt;
            await db.SaveChangesAsync();
        });
        var before = await ReadStateAsync(seed);

        // Act
        var result = await SubmitAsync(seed, seed.MemberUserId, LinkInput(seed.TaskId));

        // Assert
        Assert.That(result, Is.EqualTo(SubmissionResult.InvalidTask));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Submit_TaskFromADifferentProject_CannotBeAttachedToThisProject()
    {
        // Arrange
        var own = await SeedAsync();
        var other = await SeedAsync();
        var before = await ReadStateAsync(own);
        var otherBefore = await ReadStateAsync(other);

        // Act
        var result = await SubmitAsync(own, own.MemberUserId, LinkInput(other.TaskId));

        // Assert
        Assert.That(result, Is.EqualTo(SubmissionResult.InvalidTask));
        Assert.That(await ReadStateAsync(own), Is.EqualTo(before));
        Assert.That(await ReadStateAsync(other), Is.EqualTo(otherBefore));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Submit_CompletedOrArchivedProject_DoesNotStoreTheFile(bool archived)
    {
        // Arrange
        var seed = await SeedAsync();
        await WithDbAsync(async db =>
        {
            var project = await db.Projects.SingleAsync(item => item.Id == seed.ProjectId);
            if (archived) project.ArchivedAt = RecordedAt;
            else project.CompletedAt = RecordedAt;
            await db.SaveChangesAsync();
        });
        var before = await ReadStateAsync(seed);
        var files = StoredFiles();
        using var source = new MemoryStream([1, 2, 3]);
        var input = FileInput(seed.TaskId, source);

        // Act
        var result = await SubmitAsync(seed, seed.MemberUserId, input);

        // Assert
        Assert.That(result, Is.EqualTo(SubmissionResult.ReadOnly));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
        Assert.That(StoredFiles(), Is.EqualTo(files));
    }

    [TestCase(ProjectTaskStatus.ForReview)]
    [TestCase(ProjectTaskStatus.Done)]
    public async Task Submit_WhileUnderReviewOrDone_DoesNotChangeTheEvidenceBeingReviewed(ProjectTaskStatus status)
    {
        // Arrange
        var seed = await SeedAsync(status);
        var before = await ReadStateAsync(seed);
        var files = StoredFiles();
        using var source = new MemoryStream([1, 2, 3]);

        // Act
        var result = await SubmitAsync(seed, seed.MemberUserId, FileInput(seed.TaskId, source));

        // Assert
        Assert.That(result, Is.EqualTo(SubmissionResult.TaskLocked));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
        Assert.That(StoredFiles(), Is.EqualTo(files));
    }

    [TestCase("neither")]
    [TestCase("both")]
    [TestCase("non-http")]
    [TestCase("embedded-credentials")]
    [TestCase("too-long-notes")]
    [TestCase("empty-file")]
    [TestCase("oversized-file")]
    public async Task Submit_InvalidContent_IsRejectedEvenWithoutMvcValidation(string kind)
    {
        // Arrange: call the service directly, bypassing the browser and MVC ModelState.
        var seed = await SeedAsync();
        using var source = new MemoryStream([1]);
        var input = LinkInput(seed.TaskId);
        switch (kind)
        {
            case "neither": input.LinkUrl = null; break;
            case "both": input.File = new FormFile(source, 0, 1, "File", "evidence.txt"); break;
            case "non-http": input.LinkUrl = "file:///C:/private.txt"; break;
            case "embedded-credentials": input.LinkUrl = "https://user:password@example.test/evidence"; break;
            case "too-long-notes": input.Notes = new string('x', 1001); break;
            case "empty-file":
                input.LinkUrl = null;
                input.File = new FormFile(source, 0, 0, "File", "empty.txt");
                break;
            case "oversized-file":
                input.LinkUrl = null;
                input.File = new FormFile(source, 0, SubmitDeliverableInput.MaxFileBytes + 1L, "File", "large.bin");
                break;
        }
        var before = await ReadStateAsync(seed);
        var files = StoredFiles();

        // Act
        var result = await SubmitAsync(seed, seed.MemberUserId, input);

        // Assert
        Assert.That(result, Is.EqualTo(SubmissionResult.InvalidInput));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
        Assert.That(StoredFiles(), Is.EqualTo(files));
    }

    [Test]
    public async Task Submit_AfterTheTaskDeadline_IsRecordedAsLateAndKeepsItsOriginalDeadlineSnapshot()
    {
        // Arrange
        var deadline = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var seed = await SeedAsync(ProjectTaskStatus.InProgress, deadline: deadline);

        // Act
        var result = await SubmitAsync(seed, seed.MemberUserId, LinkInput(seed.TaskId));
        await WithDbAsync(async db =>
        {
            (await db.ProjectTasks.SingleAsync(item => item.Id == seed.TaskId)).Deadline = FutureDeadline;
            await db.SaveChangesAsync();
        });

        // Assert
        var stored = await WithDbAsync(db => db.Deliverables.AsNoTracking()
            .SingleAsync(item => item.ProjectId == seed.ProjectId));
        var record = new ContributionSubmission(stored.Id, "Task", stored.OriginalFileName,
            stored.LinkUrl, stored.Notes, stored.SubmittedAt, stored.DeadlineAtSubmission);
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(SubmissionResult.Success));
            Assert.That(stored.DeadlineAtSubmission, Is.EqualTo(deadline));
            Assert.That(record.IsLate, Is.True, "Extending the deadline must not rewrite the earlier submission's history.");
        });
        Assert.That((await ReadTaskAsync(seed)).Status, Is.EqualTo(ProjectTaskStatus.InProgress));
    }

    [Test]
    public async Task ReviewWorkflow_ReturnAllowsRevisionAndOnlyLeaderApprovalCompletesAllCurrentAssignments()
    {
        // Arrange
        var seed = await SeedAsync();
        var firstInput = LinkInput(seed.TaskId);
        var revisedInput = LinkInput(seed.TaskId);
        revisedInput.LinkUrl = "https://example.test/revised-evidence";

        // Act
        var started = await ChangeStatusAsync(seed, seed.MemberUserId, ProjectTaskStatus.InProgress);
        var submitted = await SubmitAsync(seed, seed.MemberUserId, firstInput);
        var requested = await ChangeStatusAsync(seed, seed.MemberUserId, ProjectTaskStatus.ForReview);
        var locked = await SubmitAsync(seed, seed.CoMemberUserId, revisedInput);
        var returned = await ReviewAsync(seed, seed.LeaderUserId, approve: false, revisionNotes: "Add the missing test evidence.");
        var revision = await SubmitAsync(seed, seed.CoMemberUserId, revisedInput);
        var requestedAgain = await ChangeStatusAsync(seed, seed.CoMemberUserId, ProjectTaskStatus.ForReview);
        var approved = await ReviewAsync(seed, seed.LeaderUserId, approve: true);

        // Assert
        var task = await ReadTaskAsync(seed);
        var assignments = await WithDbAsync(db => db.TaskAssignments.AsNoTracking()
            .Where(item => item.ProjectId == seed.ProjectId && item.UnassignedAt == null).ToListAsync());
        var submissions = await WithDbAsync(db => db.Deliverables.AsNoTracking()
            .Where(item => item.ProjectId == seed.ProjectId).OrderBy(item => item.Id).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(new[] { started, requested, returned, requestedAgain, approved },
                Is.All.EqualTo(TaskResult.Success));
            Assert.That(new[] { submitted, revision }, Is.All.EqualTo(SubmissionResult.Success));
            Assert.That(locked, Is.EqualTo(SubmissionResult.TaskLocked));
            Assert.That(task.Status, Is.EqualTo(ProjectTaskStatus.Done));
            Assert.That(task.ApprovedByMemberId, Is.EqualTo(seed.LeaderId));
            Assert.That(task.ApprovedAt, Is.Not.Null);
            Assert.That(task.RevisionNotes, Is.EqualTo("Add the missing test evidence."));
            Assert.That(task.ReturnedForRevisionAt, Is.Not.Null,
                "Approval must preserve the latest revision information as history.");
            Assert.That(assignments, Has.Count.EqualTo(2));
            Assert.That(assignments.All(item => item.CompletedAt == task.ApprovedAt), Is.True);
            Assert.That(submissions.Select(item => item.SubmittedByMemberId),
                Is.EqualTo(new[] { seed.MemberId, seed.CoMemberId }));
            Assert.That(submissions.Select(item => item.LinkUrl),
                Is.EqualTo(new[] { firstInput.LinkUrl, revisedInput.LinkUrl }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Status_AssigneeCannotMarkDoneDirectly_EvenWhenThatAssigneeIsTheLeader(bool leader)
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.InProgress, assignLeader: leader);
        var before = await ReadStateAsync(seed);
        var actor = leader ? seed.LeaderUserId : seed.MemberUserId;

        // Act
        var result = await ChangeStatusAsync(seed, actor, ProjectTaskStatus.Done);

        // Assert
        Assert.That(result, Is.EqualTo(TaskResult.InvalidStatus));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Review_AssignedMemberCannotApproveOrReturnTheTask(bool approve)
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        var before = await ReadStateAsync(seed);

        // Act
        var result = await ReviewAsync(seed, seed.MemberUserId, approve,
            revisionNotes: approve ? null : "A member cannot issue leader revision instructions.");

        // Assert
        Assert.That(result, Is.EqualTo(TaskResult.NotFound));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [TestCase(ProjectTaskStatus.NotStarted)]
    [TestCase(ProjectTaskStatus.InProgress)]
    [TestCase(ProjectTaskStatus.Done)]
    public async Task Review_LeaderCanReviewOnlyTasksSentForReview(ProjectTaskStatus status)
    {
        // Arrange
        var seed = await SeedAsync(status);
        var before = await ReadStateAsync(seed);

        // Act
        var result = await ReviewAsync(seed, seed.LeaderUserId, approve: true);

        // Assert
        Assert.That(result, Is.EqualTo(TaskResult.InvalidStatus));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Contributions_HistoricalProjectLevelSubmissionRemainsVisible()
    {
        // Arrange: these nullable task records were supported before task-based submission.
        var seed = await SeedAsync();
        var oldId = await WithDbAsync(async db =>
        {
            var legacy = new Deliverable
            {
                ProjectId = seed.ProjectId, SubmittedByMemberId = seed.MemberId,
                ProjectTaskId = null, SubmittedAt = RecordedAt, LinkUrl = "https://example.test/legacy-evidence",
                Notes = "Historical project-level evidence"
            };
            db.Deliverables.Add(legacy);
            await db.SaveChangesAsync();
            return legacy.Id;
        });

        // Act
        await using var scope = NewScope();
        var controller = ContributionsController(scope, seed.MemberUserId);
        var response = await controller.Index(seed.ProjectId, CancellationToken.None);

        // Assert
        Assert.That(response, Is.TypeOf<ViewResult>());
        var model = ((ViewResult)response).Model as ContributionWorkspace;
        Assert.That(model, Is.Not.Null);
        var record = model!.Members.SelectMany(item => item.Submissions).Single(item => item.Id == oldId);
        Assert.Multiple(() =>
        {
            Assert.That(record.TaskTitle, Is.Null);
            Assert.That(record.IsLate, Is.Null);
            Assert.That(record.LinkUrl, Is.EqualTo("https://example.test/legacy-evidence"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Contributions_OrdinaryMemberSeesOwnEvidence_LeaderSeesAllSubmitters(bool leader)
    {
        // Arrange
        var seed = await SeedAsync();
        Assert.That(await SubmitAsync(seed, seed.MemberUserId, LinkInput(seed.TaskId)), Is.EqualTo(SubmissionResult.Success));
        Assert.That(await SubmitAsync(seed, seed.CoMemberUserId, LinkInput(seed.TaskId)), Is.EqualTo(SubmissionResult.Success));
        await using var scope = NewScope();
        var controller = ContributionsController(scope, leader ? seed.LeaderUserId : seed.MemberUserId);

        // Act
        var response = await controller.Index(seed.ProjectId, CancellationToken.None);

        // Assert
        Assert.That(response, Is.TypeOf<ViewResult>());
        var model = ((ViewResult)response).Model as ContributionWorkspace;
        Assert.That(model, Is.Not.Null);
        var records = model!.Members.SelectMany(item => item.Submissions).ToArray();
        Assert.That(records, Has.Length.EqualTo(leader ? 2 : 1));
        if (!leader)
        {
            Assert.That(model.Members, Has.Count.EqualTo(1));
        }
    }

    [TestCase("owner", true)]
    [TestCase("leader", true)]
    [TestCase("co-assignee", false)]
    [TestCase("outsider", false)]
    [TestCase("removed-owner", false)]
    public async Task Download_AKnownFileIdDoesNotBypassExistingEvidencePrivacy(string actorKind, bool allowed)
    {
        // Arrange
        var seed = await SeedAsync();
        using var source = new MemoryStream([21, 34, 55]);
        Assert.That(await SubmitAsync(seed, seed.MemberUserId, FileInput(seed.TaskId, source)),
            Is.EqualTo(SubmissionResult.Success));
        var id = await WithDbAsync(db => db.Deliverables.Where(item => item.ProjectId == seed.ProjectId)
            .Select(item => item.Id).SingleAsync());
        if (actorKind == "removed-owner")
        {
            await WithDbAsync(async db =>
            {
                (await db.ProjectMembers.SingleAsync(item => item.Id == seed.MemberId)).RemovedAt = RecordedAt;
                await db.SaveChangesAsync();
            });
        }
        var userId = actorKind switch
        {
            "leader" => seed.LeaderUserId,
            "co-assignee" => seed.CoMemberUserId,
            "outsider" => seed.OutsiderUserId,
            _ => seed.MemberUserId
        };
        await using var scope = NewScope();
        var controller = ContributionsController(scope, userId);

        // Act
        var response = await controller.Download(seed.ProjectId, id, CancellationToken.None);

        // Assert
        if (allowed)
        {
            Assert.That(response, Is.TypeOf<FileStreamResult>());
            var file = (FileStreamResult)response;
            await using var stream = file.FileStream;
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.Multiple(() =>
            {
                Assert.That(copy.ToArray(), Is.EqualTo(new byte[] { 21, 34, 55 }));
                Assert.That(controller.Response.Headers["X-Content-Type-Options"].ToString(), Is.EqualTo("nosniff"));
            });
        }
        else
        {
            Assert.That(response, Is.TypeOf<NotFoundResult>());
        }
    }

    [Test]
    public async Task Submit_WhenDatabaseSaveFails_RollsBackEvidenceAndActivityAndRemovesTheUncommittedFile()
    {
        // Arrange
        var seed = await SeedAsync();
        using var source = new MemoryStream([1, 3, 5, 7]);
        var before = await ReadStateAsync(seed);
        var files = StoredFiles();
        failure.ProjectId = seed.ProjectId;

        // Act
        var exception = Assert.ThrowsAsync<DbUpdateException>(async () =>
            await SubmitAsync(seed, seed.MemberUserId, FileInput(seed.TaskId, source)));

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(exception, Is.Not.Null);
            Assert.That(failure.WasTriggered, Is.True);
            Assert.That(StoredFiles(), Is.EqualTo(files));
        });
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task TaskSubmit_UsesAuthorizedRouteTaskInsteadOfATamperedFormTaskId()
    {
        // Arrange: the posted payload names a different project's task.
        var seed = await SeedAsync();
        var other = await SeedAsync();
        var input = LinkInput(other.TaskId);
        await using var scope = NewScope();
        var controller = TasksController(scope, seed.MemberUserId);

        // Act
        var response = await controller.SubmitDeliverable(seed.ProjectId, seed.TaskId, input, CancellationToken.None);

        // Assert
        Assert.That(response, Is.TypeOf<RedirectToActionResult>());
        var redirect = (RedirectToActionResult)response;
        var stored = await WithDbAsync(db => db.Deliverables.AsNoTracking()
            .SingleAsync(item => item.ProjectId == seed.ProjectId));
        Assert.Multiple(() =>
        {
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.RouteValues!["openTask"], Is.EqualTo(seed.TaskId));
            Assert.That(stored.ProjectTaskId, Is.EqualTo(seed.TaskId));
        });
        Assert.That(await WithDbAsync(db => db.Deliverables.CountAsync(item => item.ProjectId == other.ProjectId)), Is.Zero);
    }

    [Test]
    public async Task TaskSubmit_InvalidLinkReopensTheSameTaskWithNotesAndFieldErrors()
    {
        // Arrange
        var seed = await SeedAsync();
        var input = new SubmitDeliverableInput
        {
            LinkUrl = "javascript:alert(1)", Notes = "Keep my work-in-progress notes."
        };
        await using var scope = NewScope();
        var controller = TasksController(scope, seed.MemberUserId);

        // Act
        var response = await controller.SubmitDeliverable(seed.ProjectId, seed.TaskId, input, CancellationToken.None);

        // Assert
        Assert.That(response, Is.TypeOf<ViewResult>());
        var view = (ViewResult)response;
        var model = view.Model as TaskWorkspace;
        Assert.That(model, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(view.ViewName, Is.EqualTo("Index"));
            Assert.That(model!.ExpandedTaskId, Is.EqualTo(seed.TaskId));
            Assert.That(model.DeliverableInput!.Notes, Is.EqualTo(input.Notes));
            Assert.That(model.DeliverableInput.LinkUrl, Is.EqualTo(input.LinkUrl));
            Assert.That(model.DeliverableInput.File, Is.Null);
            Assert.That(controller.ModelState["Deliverable.LinkUrl"]!.Errors, Is.Not.Empty);
        });
        Assert.That(await WithDbAsync(db => db.Deliverables.CountAsync(item => item.ProjectId == seed.ProjectId)), Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TaskWorkspace_InlineHistoryKeepsTheSameMemberPrivacyAsContributions(bool leader)
    {
        // Arrange
        var seed = await SeedAsync();
        Assert.That(await SubmitAsync(seed, seed.MemberUserId, LinkInput(seed.TaskId)), Is.EqualTo(SubmissionResult.Success));
        var coInput = LinkInput(seed.TaskId);
        coInput.Notes = "Co-assignee private review notes";
        Assert.That(await SubmitAsync(seed, seed.CoMemberUserId, coInput), Is.EqualTo(SubmissionResult.Success));
        await using var scope = NewScope();
        var controller = TasksController(scope, leader ? seed.LeaderUserId : seed.MemberUserId);

        // Act
        var response = await controller.Index(seed.ProjectId, CancellationToken.None, seed.TaskId);

        // Assert
        Assert.That(response, Is.TypeOf<ViewResult>());
        var model = ((ViewResult)response).Model as TaskWorkspace;
        Assert.That(model, Is.Not.Null);
        var history = model!.Tasks.Single(item => item.Id == seed.TaskId).Deliverables;
        Assert.Multiple(() =>
        {
            Assert.That(model.ExpandedTaskId, Is.EqualTo(seed.TaskId));
            Assert.That(history, Has.Count.EqualTo(leader ? 2 : 1));
            if (!leader)
            {
                Assert.That(history.All(item => item.IsMine), Is.True);
                Assert.That(history.Any(item => item.Notes == coInput.Notes), Is.False);
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LegacySubmissionRoute_RedirectsToTasksWithoutCreatingEvidence(bool post)
    {
        // Arrange
        var seed = await SeedAsync();
        var before = await ReadStateAsync(seed);
        await using var scope = NewScope();
        var controller = ContributionsController(scope, seed.MemberUserId);

        // Act
        var response = post
            ? await controller.Submit(seed.ProjectId, LinkInput(seed.TaskId), CancellationToken.None)
            : await controller.Submit(seed.ProjectId, CancellationToken.None, seed.TaskId);

        // Assert
        Assert.That(response, Is.TypeOf<RedirectToActionResult>());
        var redirect = (RedirectToActionResult)response;
        Assert.Multiple(() =>
        {
            Assert.That(redirect.ControllerName, Is.EqualTo("Tasks"));
            Assert.That(redirect.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.RouteValues!["projectId"], Is.EqualTo(seed.ProjectId));
            Assert.That(redirect.RouteValues["openTask"], Is.EqualTo(seed.TaskId));
        });
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [TestCase("own")]
    [TestCase("co-assignee")]
    [TestCase("removed-assignee")]
    [TestCase("legacy-not-started")]
    public async Task Status_CannotSelectNotStartedAfterAnyTaskEvidenceExists(string evidenceSource)
    {
        // Arrange: the rule applies to the shared task, including historical submitters.
        var seed = await SeedAsync();
        if (evidenceSource == "legacy-not-started")
        {
            await AddHistoricalEvidenceAsync(seed, seed.TaskId, seed.CoMemberId);
        }
        else
        {
            var submitter = evidenceSource == "own" ? seed.MemberUserId : seed.CoMemberUserId;
            Assert.That(await SubmitAsync(seed, submitter, LinkInput(seed.TaskId)), Is.EqualTo(SubmissionResult.Success));
            if (evidenceSource == "removed-assignee")
            {
                await WithDbAsync(async db =>
                {
                    (await db.ProjectMembers.SingleAsync(item => item.Id == seed.CoMemberId)).RemovedAt = RecordedAt;
                    (await db.TaskAssignments.SingleAsync(item => item.ProjectId == seed.ProjectId
                        && item.ProjectTaskId == seed.TaskId && item.ProjectMemberId == seed.CoMemberId)).UnassignedAt = RecordedAt;
                    await db.SaveChangesAsync();
                });
            }
        }
        var before = await ReadStateAsync(seed);

        // Act
        var result = await ChangeStatusAsync(seed, seed.MemberUserId, ProjectTaskStatus.NotStarted);

        // Assert
        Assert.That(result, Is.EqualTo(TaskResult.InvalidStatus));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before),
            "Even a legacy NotStarted-to-NotStarted request must be rejected once evidence exists.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Status_EvidenceForAnotherTaskOrLegacyProjectLevelEvidenceDoesNotBlockThisTask(bool anotherTask)
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.InProgress);
        int? evidenceTaskId = null;
        if (anotherTask)
        {
            evidenceTaskId = await WithDbAsync(async db =>
            {
                var other = new ProjectTask
                {
                    ProjectId = seed.ProjectId, Title = "A different task", Deadline = FutureDeadline,
                    Status = ProjectTaskStatus.InProgress
                };
                db.ProjectTasks.Add(other);
                await db.SaveChangesAsync();
                return other.Id;
            });
        }
        await AddHistoricalEvidenceAsync(seed, evidenceTaskId, seed.CoMemberId);

        // Act
        var result = await ChangeStatusAsync(seed, seed.MemberUserId, ProjectTaskStatus.NotStarted);

        // Assert
        Assert.That(result, Is.EqualTo(TaskResult.Success));
        Assert.That((await ReadTaskAsync(seed)).Status, Is.EqualTo(ProjectTaskStatus.NotStarted));
    }

    [Test]
    public async Task TaskWorkspace_HasSubmittedWorkIncludesPrivateCoAssigneeEvidence()
    {
        // Arrange: the viewer has not submitted anything and cannot read the teammate's private notes.
        var seed = await SeedAsync();
        var evidence = LinkInput(seed.TaskId);
        evidence.Notes = "Private co-assignee evidence";
        Assert.That(await SubmitAsync(seed, seed.CoMemberUserId, evidence), Is.EqualTo(SubmissionResult.Success));
        await using var scope = NewScope();
        var controller = TasksController(scope, seed.MemberUserId);

        // Act
        var response = await controller.Index(seed.ProjectId, CancellationToken.None, seed.TaskId);

        // Assert
        Assert.That(response, Is.TypeOf<ViewResult>());
        var workspace = ((ViewResult)response).Model as TaskWorkspace;
        Assert.That(workspace, Is.Not.Null);
        var task = workspace!.Tasks.Single(item => item.Id == seed.TaskId);
        Assert.Multiple(() =>
        {
            Assert.That(task.HasSubmittedWork, Is.True,
                "The Not started option must be unavailable even when the submission's contents are private.");
            Assert.That(task.Deliverables, Is.Empty);
            Assert.That(task.Status, Is.EqualTo(ProjectTaskStatus.InProgress));
        });
    }

    [Test]
    public async Task Submit_WhenUploadFails_DoesNotStartTheTaskOrKeepAPartialFile()
    {
        // Arrange
        var seed = await SeedAsync();
        var before = await ReadStateAsync(seed);
        var files = StoredFiles();
        var input = new SubmitDeliverableInput { TaskId = seed.TaskId, File = new FailingUpload() };

        // Act
        var exception = Assert.ThrowsAsync<IOException>(async () =>
            await SubmitAsync(seed, seed.MemberUserId, input));

        // Assert
        Assert.That(exception, Is.Not.Null);
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
        Assert.That(StoredFiles(), Is.EqualTo(files));
    }

    [Test]
    public async Task ReturnForRevision_TrimsNotesAndStoresTheReturnTimeAndAuditTogether()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        var before = DateTimeOffset.UtcNow;
        const string notes = "Add the missing screenshots and explain the result.";

        // Act
        var result = await ReviewAsync(seed, seed.LeaderUserId, approve: false, revisionNotes: "  " + notes + "\r\n");

        // Assert
        var task = await ReadTaskAsync(seed);
        var activity = await WithDbAsync(db => db.ProjectActivities.AsNoTracking()
            .SingleAsync(item => item.ProjectId == seed.ProjectId && item.EventType == "TaskReturned"));
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(TaskResult.Success));
            Assert.That(task.Status, Is.EqualTo(ProjectTaskStatus.InProgress));
            Assert.That(task.RevisionNotes, Is.EqualTo(notes));
            Assert.That(task.ReturnedForRevisionAt, Is.Not.Null);
            Assert.That(task.ReturnedForRevisionAt!.Value, Is.InRange(before, DateTimeOffset.UtcNow));
            Assert.That(task.ApprovedAt, Is.Null);
            Assert.That(activity.ActorMemberId, Is.EqualTo(seed.LeaderId));
            Assert.That(activity.Description, Does.Contain(notes));
            Assert.That(activity.Description, Does.Contain(task.Title));
            Assert.That(activity.OccurredAt, Is.EqualTo(task.ReturnedForRevisionAt));
        });
    }

    [Test]
    public async Task ReturnForRevision_BlankLaterNotesClearTheLatestNoteButPreservePreviousAudit()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        const string firstNotes = "Clarify the test results.";
        Assert.That(await ReviewAsync(seed, seed.LeaderUserId, approve: false, revisionNotes: firstNotes),
            Is.EqualTo(TaskResult.Success));
        var previousTask = await ReadTaskAsync(seed);
        var previousAudit = await WithDbAsync(db => db.ProjectActivities.AsNoTracking()
            .SingleAsync(item => item.ProjectId == seed.ProjectId && item.EventType == "TaskReturned"));
        Assert.That(await ChangeStatusAsync(seed, seed.MemberUserId, ProjectTaskStatus.ForReview), Is.EqualTo(TaskResult.Success));
        var secondReturnStarted = DateTimeOffset.UtcNow;

        // Act
        var result = await ReviewAsync(seed, seed.LeaderUserId, approve: false, revisionNotes: " \r\n\t ");

        // Assert
        var task = await ReadTaskAsync(seed);
        var audits = await WithDbAsync(db => db.ProjectActivities.AsNoTracking()
            .Where(item => item.ProjectId == seed.ProjectId && item.EventType == "TaskReturned")
            .OrderBy(item => item.Id).ToListAsync());
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(TaskResult.Success));
            Assert.That(task.RevisionNotes, Is.Null);
            Assert.That(task.ReturnedForRevisionAt, Is.GreaterThanOrEqualTo(previousTask.ReturnedForRevisionAt));
            Assert.That(task.ReturnedForRevisionAt!.Value, Is.InRange(secondReturnStarted, DateTimeOffset.UtcNow));
            Assert.That(audits, Has.Count.EqualTo(2));
            Assert.That(audits[0].Id, Is.EqualTo(previousAudit.Id));
            Assert.That(audits[0].Description, Is.EqualTo(previousAudit.Description));
            Assert.That(audits[0].OccurredAt, Is.EqualTo(previousAudit.OccurredAt));
            Assert.That(audits[1].Description, Does.Not.Contain(firstNotes));
        });
    }

    [TestCase(1000, TaskResult.Success)]
    [TestCase(1001, TaskResult.InvalidRevisionNotes)]
    public async Task ReturnForRevision_EnforcesTheNoteLengthAtTheServiceBoundary(int length, TaskResult expected)
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        var before = await ReadStateAsync(seed);
        var notes = new string('n', length);

        // Act: bypass MVC to exercise the write-path validation itself.
        var result = await ReviewAsync(seed, seed.LeaderUserId, approve: false, revisionNotes: notes);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
        if (expected == TaskResult.Success)
        {
            var task = await ReadTaskAsync(seed);
            Assert.Multiple(() =>
            {
                Assert.That(task.RevisionNotes, Is.EqualTo(notes));
                Assert.That(task.ReturnedForRevisionAt, Is.Not.Null);
                Assert.That(task.Status, Is.EqualTo(ProjectTaskStatus.InProgress));
            });
        }
        else
        {
            Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReturnForRevision_ClosedProjectCannotReceiveRevisionNotes(bool archived)
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        await WithDbAsync(async db =>
        {
            var project = await db.Projects.SingleAsync(item => item.Id == seed.ProjectId);
            if (archived) project.ArchivedAt = RecordedAt;
            else project.CompletedAt = RecordedAt;
            await db.SaveChangesAsync();
        });
        var before = await ReadStateAsync(seed);

        // Act
        var result = await ReviewAsync(seed, seed.LeaderUserId, approve: false, revisionNotes: "Requested changes");

        // Assert
        Assert.That(result, Is.EqualTo(TaskResult.ReadOnly));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task ReturnForRevision_SaveFailureRollsBackNotesTimestampStatusAndActivity()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        var before = await ReadStateAsync(seed);
        failure.ReturnProjectId = seed.ProjectId;

        // Act
        var exception = Assert.ThrowsAsync<DbUpdateException>(async () =>
            await ReviewAsync(seed, seed.LeaderUserId, approve: false, revisionNotes: "Changes that must roll back."));

        // Assert
        Assert.That(exception, Is.Not.Null);
        Assert.That(failure.WasTriggered, Is.True);
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Status_ForReviewRequiresConfirmation_OpeningThenCancellingDoesNotWrite()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.InProgress);
        var before = await ReadStateAsync(seed);
        await using var scope = NewScope();
        var controller = TasksController(scope, seed.MemberUserId);

        // Act: the first POST opens the confirmation; cancelling means no confirmed POST.
        var response = await controller.Status(seed.ProjectId, seed.TaskId, ProjectTaskStatus.ForReview,
            CancellationToken.None);

        // Assert
        Assert.That(response, Is.TypeOf<ViewResult>());
        var view = (ViewResult)response;
        var confirmation = view.Model as TaskWorkflowConfirmation;
        Assert.That(confirmation, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(view.ViewName, Is.EqualTo("ConfirmWorkflow"));
            Assert.That(confirmation!.TaskId, Is.EqualTo(seed.TaskId));
            Assert.That(confirmation.ProjectId, Is.EqualTo(seed.ProjectId));
            Assert.That(confirmation.IsRevision, Is.False);
        });
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Status_ConfirmedForReviewChangesTheTaskOnceAndLocksFurtherSubmissions()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.InProgress);
        await using var scope = NewScope();
        var controller = TasksController(scope, seed.MemberUserId);

        // Act
        var response = await controller.Status(seed.ProjectId, seed.TaskId, ProjectTaskStatus.ForReview,
            CancellationToken.None, confirmed: true);
        var lateUpload = await SubmitAsync(seed, seed.CoMemberUserId, LinkInput(seed.TaskId));

        // Assert
        Assert.That(response, Is.TypeOf<RedirectToActionResult>());
        Assert.That((await ReadTaskAsync(seed)).Status, Is.EqualTo(ProjectTaskStatus.ForReview));
        Assert.That(lateUpload, Is.EqualTo(SubmissionResult.TaskLocked));
        Assert.That(await WithDbAsync(db => db.ProjectActivities.CountAsync(item =>
            item.ProjectId == seed.ProjectId && item.EventType == "TaskStatusChanged")), Is.EqualTo(1));
    }

    [Test]
    public async Task Review_UnconfirmedReturnShowsOptionalNotesWithoutChangingTheTask()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        var before = await ReadStateAsync(seed);
        const string notes = "Please add the result screenshot.";
        await using var scope = NewScope();
        var controller = TasksController(scope, seed.LeaderUserId);

        // Act
        var response = await controller.Review(seed.ProjectId, seed.TaskId, approve: false,
            ct: CancellationToken.None, revisionNotes: notes);

        // Assert
        Assert.That(response, Is.TypeOf<ViewResult>());
        var view = (ViewResult)response;
        var confirmation = view.Model as TaskWorkflowConfirmation;
        Assert.That(confirmation, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(view.ViewName, Is.EqualTo("ConfirmWorkflow"));
            Assert.That(confirmation!.IsRevision, Is.True);
            Assert.That(confirmation.RevisionNotes, Is.EqualTo(notes));
            Assert.That(confirmation.TaskId, Is.EqualTo(seed.TaskId));
        });
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Review_ConfirmedReturnPersistsTheLeaderNotes()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        const string notes = "Explain the test case that failed.";
        await using var scope = NewScope();
        var controller = TasksController(scope, seed.LeaderUserId);

        // Act
        var response = await controller.Review(seed.ProjectId, seed.TaskId, approve: false,
            ct: CancellationToken.None, revisionNotes: notes, confirmed: true);

        // Assert
        Assert.That(response, Is.TypeOf<RedirectToActionResult>());
        var task = await ReadTaskAsync(seed);
        Assert.Multiple(() =>
        {
            Assert.That(task.Status, Is.EqualTo(ProjectTaskStatus.InProgress));
            Assert.That(task.RevisionNotes, Is.EqualTo(notes));
            Assert.That(task.ReturnedForRevisionAt, Is.Not.Null);
        });
    }

    [Test]
    public async Task Review_ConfirmedOverlongNotesReopenConfirmationAndPreserveTheTypedText()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        var before = await ReadStateAsync(seed);
        var notes = new string('n', 1001);
        await using var scope = NewScope();
        var controller = TasksController(scope, seed.LeaderUserId);

        // Act
        var response = await controller.Review(seed.ProjectId, seed.TaskId, approve: false,
            ct: CancellationToken.None, revisionNotes: notes, confirmed: true);

        // Assert
        Assert.That(response, Is.TypeOf<ViewResult>());
        var view = (ViewResult)response;
        var confirmation = view.Model as TaskWorkflowConfirmation;
        Assert.That(confirmation, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(view.ViewName, Is.EqualTo("ConfirmWorkflow"));
            Assert.That(confirmation!.RevisionNotes, Is.EqualTo(notes));
            Assert.That(confirmation.IsRevision, Is.True);
            Assert.That(controller.ModelState.IsValid, Is.False);
        });
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Status_ConfirmedRequestRechecksAssignmentAfterTheConfirmationWasOpened()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.InProgress);
        await using (var promptScope = NewScope())
        {
            var prompt = await TasksController(promptScope, seed.MemberUserId).Status(seed.ProjectId, seed.TaskId,
                ProjectTaskStatus.ForReview, CancellationToken.None);
            Assert.That(prompt, Is.TypeOf<ViewResult>());
        }
        await WithDbAsync(async db =>
        {
            (await db.TaskAssignments.SingleAsync(item => item.ProjectId == seed.ProjectId
                && item.ProjectTaskId == seed.TaskId && item.ProjectMemberId == seed.MemberId)).UnassignedAt = RecordedAt;
            await db.SaveChangesAsync();
        });
        var before = await ReadStateAsync(seed);
        await using var confirmScope = NewScope();

        // Act
        var response = await TasksController(confirmScope, seed.MemberUserId).Status(seed.ProjectId, seed.TaskId,
            ProjectTaskStatus.ForReview, CancellationToken.None, confirmed: true);

        // Assert
        Assert.That(response, Is.TypeOf<NotFoundResult>());
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Review_ConfirmedReturnRechecksLeadershipAfterTheConfirmationWasOpened()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        await using (var promptScope = NewScope())
        {
            var prompt = await TasksController(promptScope, seed.LeaderUserId).Review(seed.ProjectId, seed.TaskId,
                approve: false, ct: CancellationToken.None);
            Assert.That(prompt, Is.TypeOf<ViewResult>());
        }
        await WithDbAsync(async db =>
        {
            (await db.ProjectMembers.SingleAsync(item => item.Id == seed.LeaderId)).IsLeader = false;
            (await db.ProjectMembers.SingleAsync(item => item.Id == seed.CoMemberId)).IsLeader = true;
            await db.SaveChangesAsync();
        });
        var before = await ReadStateAsync(seed);
        await using var confirmScope = NewScope();

        // Act
        var response = await TasksController(confirmScope, seed.LeaderUserId).Review(seed.ProjectId, seed.TaskId,
            approve: false, ct: CancellationToken.None, revisionNotes: "Stale instructions", confirmed: true);

        // Assert
        Assert.That(response, Is.TypeOf<NotFoundResult>());
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task Review_StaleConfirmedReturnCannotReopenAnAlreadyApprovedTask()
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.ForReview);
        await using (var promptScope = NewScope())
        {
            var prompt = await TasksController(promptScope, seed.LeaderUserId).Review(seed.ProjectId, seed.TaskId,
                approve: false, ct: CancellationToken.None);
            Assert.That(prompt, Is.TypeOf<ViewResult>());
        }
        Assert.That(await ReviewAsync(seed, seed.LeaderUserId, approve: true), Is.EqualTo(TaskResult.Success));
        var before = await ReadStateAsync(seed);
        await using var confirmScope = NewScope();

        // Act
        var response = await TasksController(confirmScope, seed.LeaderUserId).Review(seed.ProjectId, seed.TaskId,
            approve: false, ct: CancellationToken.None, revisionNotes: "Old confirmation", confirmed: true);

        // Assert
        Assert.That(response, Is.TypeOf<RedirectToActionResult>());
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    private AsyncServiceScope NewScope() =>
        (provider ?? throw new InvalidOperationException("Test services are unavailable.")).CreateAsyncScope();

    [TestCase(false, -1, TaskResult.PastDeadline)]
    [TestCase(false, 0, TaskResult.PastDeadline)]
    [TestCase(false, 15, TaskResult.Success)]
    [TestCase(true, -1, TaskResult.Success)]
    public async Task SaveTask_RequiresFuturePhilippineDeadlineOnlyOnCreation(
        bool edit, int minutes, TaskResult expected)
    {
        // Arrange
        var deadline = DateTimeOffset.UtcNow.ToOffset(ProjectTaskService.DeadlineOffset).AddMinutes(minutes);
        var seed = await SeedAsync(deadline: deadline);
        var input = new EditTaskInput
        {
            Title = "Review evidence", Deadline = deadline.DateTime, AssigneeIds = [seed.MemberId]
        };

        // Act
        var (result, emails) = await WithDbAsync(db => new ProjectTaskService(db, new ProjectWorkspaceService(db))
            .SaveAsync(seed.ProjectId, edit ? seed.TaskId : null, seed.LeaderUserId, input, CancellationToken.None));

        // Assert
        var count = await WithDbAsync(db => db.ProjectTasks.CountAsync(t => t.ProjectId == seed.ProjectId));
        var created = !edit && expected == TaskResult.Success;
        Assert.That(result, Is.EqualTo(expected));
        Assert.That(count, Is.EqualTo(created ? 2 : 1));
        Assert.That(emails.Length, Is.EqualTo(created ? 1 : 0));
        if (expected == TaskResult.PastDeadline)
        {
            Assert.That((await ReadStateAsync(seed)).ActivityCount, Is.Zero);
        }
    }

    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, true)]
    public async Task ProjectComplete_RequiresLeaderAndConfirmation(bool leader, bool confirmed, bool shouldComplete)
    {
        // Arrange
        var seed = await SeedAsync();
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var evaluation = new PeerEvaluationService(db, new ProjectWorkspaceService(db));
        await evaluation.SetOpenAsync(seed.ProjectId, seed.LeaderUserId, true, CancellationToken.None);
        await SubmitAllAsync(seed, evaluation);
        await evaluation.SetOpenAsync(seed.ProjectId, seed.LeaderUserId, false, CancellationToken.None);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, leader ? seed.LeaderUserId : seed.MemberUserId)], "TestAuthentication"))
        };
        var controller = new ProjectsController(db, users, new ProjectWorkspaceService(db))
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new MemoryTempDataProvider())
        };

        // Act
        var response = await controller.Complete(seed.ProjectId, CancellationToken.None, confirmed);

        // Assert
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == seed.ProjectId);
        var events = await db.ProjectActivities.CountAsync(a => a.ProjectId == seed.ProjectId && a.EventType == "ProjectCompleted");
        Assert.That(response, Is.TypeOf(leader ? typeof(RedirectToActionResult) : typeof(NotFoundResult)));
        Assert.That(project.CompletedAt.HasValue, Is.EqualTo(shouldComplete));
        Assert.That(events, Is.EqualTo(shouldComplete ? 1 : 0));
    }

    private static PeerRatingInput[] RatingsFor(Scenario seed, int rater, int quality = 4) =>
        new[] { seed.LeaderId, seed.MemberId, seed.CoMemberId }.Where(id => id != rater)
            .Select(id => new PeerRatingInput
            {
                MemberId = id, QualityOfWork = quality, Reliability = 5, Teamwork = 3, Participation = 4,
                Comment = $"Quality {quality}"
            }).ToArray();

    private static async Task SubmitAllAsync(Scenario seed, PeerEvaluationService service)
    {
        foreach (var (user, member) in new[] { (seed.LeaderUserId, seed.LeaderId),
            (seed.MemberUserId, seed.MemberId), (seed.CoMemberUserId, seed.CoMemberId) })
        {
            Assert.That(await service.SubmitAsync(seed.ProjectId, user, RatingsFor(seed, member), CancellationToken.None),
                Is.EqualTo(EvaluationResult.Success));
        }
    }

    [Test]
    public async Task PeerEvaluation_EditableUntilLeaderConfirmsAfterEveryoneSubmits()
    {
        var seed = await SeedAsync();
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, seed.LeaderUserId)], "TestAuthentication"))
        };
        var projects = new ProjectWorkspaceService(db);
        var service = new PeerEvaluationService(db, projects);
        var controller = new PeerEvaluationsController(db, users, service)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new MemoryTempDataProvider())
        };
        var id = seed.ProjectId;
        var ct = CancellationToken.None;
        async Task<PeerEvaluationWorkspace> ReadAsync()
        {
            db.ChangeTracker.Clear();
            return (PeerEvaluationWorkspace)((ViewResult)await controller.Index(id, ct)).Model!;
        }

        Assert.That(await projects.CloseAsync(id, false, seed.LeaderUserId, ct), Is.EqualTo(WorkspaceResult.EvaluationRequired));
        Assert.That(await service.SetOpenAsync(id, seed.LeaderUserId, true, ct), Is.EqualTo(EvaluationResult.Success));
        Assert.That(await service.SetOpenAsync(id, seed.LeaderUserId, false, ct), Is.EqualTo(EvaluationResult.Incomplete));
        foreach (var archive in new[] { true, false })
            Assert.That(await projects.CloseAsync(id, archive, seed.LeaderUserId, ct), Is.EqualTo(WorkspaceResult.EvaluationOpen));

        await SubmitAllAsync(seed, service);
        Assert.That(await service.SetOpenAsync(id, seed.MemberUserId, false, ct), Is.EqualTo(EvaluationResult.NotFound));
        Assert.That(await controller.Close(id, ct), Is.TypeOf<BadRequestResult>());
        Assert.That(await service.SubmitAsync(id, seed.LeaderUserId, RatingsFor(seed, seed.LeaderId, 2), ct),
            Is.EqualTo(EvaluationResult.Success));
        var open = await ReadAsync();
        Assert.That(open.CanClose, Is.True);
        Assert.That(open.SubmittedCount, Is.EqualTo(3));
        Assert.That(open.Averages, Is.Empty);
        Assert.That(open.Targets.All(t => t.Saved is { QualityOfWork: 2, Comment: "Quality 2" }), Is.True);

        await controller.Close(id, ct, confirmed: true);
        var closed = await ReadAsync();
        Assert.That(closed.IsOpen, Is.False);
        Assert.That(closed.CanManage, Is.True);
        var before = await ReadStateAsync(seed);
        var tasks = new ProjectTaskService(db, projects);
        Assert.That(await tasks.DeleteAsync(id, seed.TaskId, seed.LeaderUserId, ct), Is.EqualTo(TaskResult.ReadOnly));
        Assert.That(await db.ProjectTasks.AnyAsync(t => t.ProjectId == id && t.Id == seed.TaskId, ct), Is.True);
        foreach (var taskId in new int?[] { null, seed.TaskId })
            Assert.That((await tasks.SaveAsync(id, taskId, seed.LeaderUserId, new EditTaskInput(), ct)).Result,
                Is.EqualTo(TaskResult.ReadOnly));
        Assert.That(await tasks.UpdateStatusAsync(id, seed.TaskId, seed.MemberUserId, ProjectTaskStatus.InProgress, ct),
            Is.EqualTo(TaskResult.ReadOnly));
        Assert.That(await tasks.ReviewAsync(id, seed.TaskId, seed.LeaderUserId, true, ct), Is.EqualTo(TaskResult.ReadOnly));
        Assert.That(await SubmitAsync(seed, seed.MemberUserId, LinkInput(seed.TaskId)), Is.EqualTo(SubmissionResult.ReadOnly));
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
        Assert.That(closed.Averages.Select(a => a.Overall), Is.EquivalentTo(new[] { 4m, 3.75m, 3.75m }));
        Assert.That(await service.SubmitAsync(id, seed.LeaderUserId, RatingsFor(seed, seed.LeaderId), ct),
            Is.EqualTo(EvaluationResult.Unavailable));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ProjectArchive_RoundTrip_PreservesCompletionEvaluationAndEvidence(bool completed)
    {
        // Arrange
        var seed = await SeedAsync(ProjectTaskStatus.Done);
        await AddHistoricalEvidenceAsync(seed, seed.TaskId, seed.MemberId);
        await WithDbAsync(async db =>
        {
            var evaluations = new PeerEvaluationService(db, new ProjectWorkspaceService(db));
            Assert.That(await evaluations.SetOpenAsync(seed.ProjectId, seed.LeaderUserId, true, CancellationToken.None),
                Is.EqualTo(EvaluationResult.Success));
            await SubmitAllAsync(seed, evaluations);
            Assert.That(await evaluations.SetOpenAsync(seed.ProjectId, seed.LeaderUserId, false, CancellationToken.None),
                Is.EqualTo(EvaluationResult.Success));
        });
        if (completed)
        {
            Assert.That(await WithDbAsync(db => new ProjectWorkspaceService(db)
                .CloseAsync(seed.ProjectId, false, seed.LeaderUserId, CancellationToken.None)), Is.EqualTo(WorkspaceResult.Success));
        }
        var before = await ReadStateAsync(seed);

        // Act
        var archive = await ArchiveAsync(seed);
        var archived = await WithDbAsync(db => db.Projects.SingleAsync(p => p.Id == seed.ProjectId));
        var closedAt = await WithDbAsync(db => db.PeerEvaluations.Where(e => e.ProjectId == seed.ProjectId)
            .Select(e => e.ClosedAt).SingleAsync());
        var unarchive = await UnarchiveAsync(seed.ProjectId, seed.LeaderUserId);

        // Assert
        var after = await ReadStateAsync(seed);
        await WithDbAsync(async db =>
        {
            var project = await db.Projects.SingleAsync(p => p.Id == seed.ProjectId);
            var evaluation = await db.PeerEvaluations.SingleAsync(e => e.ProjectId == seed.ProjectId);
            var history = await db.ProjectActivities.Where(a => a.ProjectId == seed.ProjectId)
                .OrderBy(a => a.Id).ToListAsync();
            var members = await db.ProjectMembers.Where(m => m.ProjectId == seed.ProjectId && m.RemovedAt == null)
                .Select(m => m.Id).ToListAsync();
            var evidence = await db.Deliverables.SingleAsync(d => d.ProjectId == seed.ProjectId);
            var ratings = await db.PeerRatings.CountAsync(r => r.ProjectId == seed.ProjectId);
            Assert.Multiple(() =>
            {
                Assert.That(archive, Is.EqualTo(WorkspaceResult.Success));
                Assert.That(archived.ArchivedAt, Is.Not.Null);
                Assert.That(unarchive, Is.EqualTo(WorkspaceResult.Success));
                Assert.That(project.ArchivedAt, Is.Null);
                Assert.That(project.CompletedAt.HasValue, Is.EqualTo(completed));
                Assert.That(project.CompletedAt, Is.EqualTo(archived.CompletedAt));
                Assert.That(new ProjectWorkspace(project, [], true, 12).IsReadOnly, Is.EqualTo(completed));
                Assert.That(closedAt, Is.Not.Null);
                Assert.That(evaluation.ClosedAt, Is.EqualTo(closedAt));
                Assert.That(ratings, Is.EqualTo(6));
                Assert.That(members, Is.EquivalentTo(new[] { seed.LeaderId, seed.MemberId, seed.CoMemberId }));
                Assert.That(evidence.ProjectTaskId, Is.EqualTo(seed.TaskId));
                Assert.That(evidence.SubmittedByMemberId, Is.EqualTo(seed.MemberId));
                var expected = before with { ActivityCount = before.ActivityCount + 2 };
                Assert.That(after, Is.EqualTo(expected));
                Assert.That(history.Where(a => a.EventType is "ProjectArchived" or "ProjectUnarchived")
                    .Select(a => (a.EventType, a.ActorMemberId)), Is.EqualTo(new[]
                    {
                        ("ProjectArchived", seed.LeaderId), ("ProjectUnarchived", seed.LeaderId)
                    }));
            });
        });
    }

    [Test]
    public async Task ProjectArchive_UnarchiveRequiresProjectLeader()
    {
        // Arrange
        var seed = await SeedAsync();
        await ArchiveAsync(seed);
        var before = await ReadStateAsync(seed);

        // Act
        var member = await UnarchiveAsync(seed.ProjectId, seed.MemberUserId);
        var outsider = await UnarchiveAsync(seed.ProjectId, seed.OutsiderUserId);

        // Assert
        Assert.That(member, Is.EqualTo(WorkspaceResult.NotFound));
        Assert.That(outsider, Is.EqualTo(WorkspaceResult.NotFound));
        Assert.That(await WithDbAsync(db => db.Projects.AnyAsync(p => p.Id == seed.ProjectId && p.ArchivedAt != null)), Is.True);
        Assert.That(await ReadStateAsync(seed), Is.EqualTo(before));
    }

    [Test]
    public async Task ProjectArchive_UnarchiveRequiresGroupRestoration()
    {
        // Arrange
        var seed = await SeedAsync();
        await ArchiveAsync(seed);
        var groupId = await WithDbAsync(db => db.Projects.Where(p => p.Id == seed.ProjectId)
            .Select(p => p.ProjectGroupId).SingleAsync());
        var group = await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(groupId, true, seed.LeaderUserId));
        Assert.That(group.Succeeded, Is.True);
        var before = await ReadStateAsync(seed);

        // Act
        var blocked = await UnarchiveAsync(seed.ProjectId, seed.LeaderUserId);
        var unchanged = await ReadStateAsync(seed);
        var restored = await WithDbAsync(db => new GroupWorkspaceService(db).SetArchivedAsync(groupId, false, seed.LeaderUserId));
        var retry = await UnarchiveAsync(seed.ProjectId, seed.LeaderUserId);

        // Assert
        Assert.That(blocked, Is.EqualTo(WorkspaceResult.GroupArchived));
        Assert.That(unchanged, Is.EqualTo(before));
        Assert.That(restored.Succeeded, Is.True);
        Assert.That(retry, Is.EqualTo(WorkspaceResult.Success));
    }

    [Test]
    public async Task ProjectArchive_InvalidAndConcurrentRequests_LogOnlyRealTransitions()
    {
        // Arrange
        var seed = await SeedAsync();

        // Act
        var missing = await UnarchiveAsync(-1, seed.LeaderUserId);
        var active = await UnarchiveAsync(seed.ProjectId, seed.LeaderUserId);
        var archives = await Task.WhenAll(ArchiveAsync(seed), ArchiveAsync(seed));
        var restores = await Task.WhenAll(UnarchiveAsync(seed.ProjectId, seed.LeaderUserId),
            UnarchiveAsync(seed.ProjectId, seed.LeaderUserId));

        // Assert
        var events = await WithDbAsync(db => db.ProjectActivities.Where(a => a.ProjectId == seed.ProjectId)
            .OrderBy(a => a.Id).Select(a => a.EventType).ToListAsync());
        Assert.That(missing, Is.EqualTo(WorkspaceResult.NotFound));
        Assert.That(active, Is.EqualTo(WorkspaceResult.NotArchived));
        Assert.That(archives, Is.EquivalentTo(new[] { WorkspaceResult.Success, WorkspaceResult.AlreadyArchived }));
        Assert.That(restores, Is.EquivalentTo(new[] { WorkspaceResult.Success, WorkspaceResult.NotArchived }));
        Assert.That(events, Is.EqualTo(new[] { "ProjectArchived", "ProjectUnarchived" }));
    }

    private Task<WorkspaceResult> ArchiveAsync(Scenario seed) =>
        WithDbAsync(db => new ProjectWorkspaceService(db).CloseAsync(seed.ProjectId, true, seed.LeaderUserId, CancellationToken.None));

    private Task<WorkspaceResult> UnarchiveAsync(int projectId, string userId) =>
        WithDbAsync(db => new ProjectWorkspaceService(db).UnarchiveAsync(projectId, userId, CancellationToken.None));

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

    private ContributionService ContributionService(ApplicationDbContext db) =>
        new(db, new ProjectWorkspaceService(db), new TestWebEnvironment(uploadRoot),
            NullLogger<ContributionService>.Instance);

    private ContributionsController ContributionsController(AsyncServiceScope scope, string userId)
    {
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId)], "TestAuthentication"))
        };
        return new ContributionsController(db, users, ContributionService(db), NullLogger<ContributionsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new MemoryTempDataProvider())
        };
    }

    private TasksController TasksController(AsyncServiceScope scope, string userId)
    {
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId)], "TestAuthentication"))
        };
        return new TasksController(db, users, new ProjectTaskService(db, new ProjectWorkspaceService(db)),
            new NoEmailSender(), NullLogger<TasksController>.Instance, ContributionService(db))
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new MemoryTempDataProvider())
        };
    }

    private Task<SubmissionResult> SubmitAsync(Scenario seed, string userId, SubmitDeliverableInput input) =>
        WithDbAsync(db => ContributionService(db).SubmitAsync(seed.ProjectId, userId, input, CancellationToken.None));

    private Task<TaskResult> ChangeStatusAsync(Scenario seed, string userId, ProjectTaskStatus status) =>
        WithDbAsync(db => new ProjectTaskService(db, new ProjectWorkspaceService(db))
            .UpdateStatusAsync(seed.ProjectId, seed.TaskId, userId, status, CancellationToken.None));

    private Task<TaskResult> ReviewAsync(Scenario seed, string userId, bool approve, string? revisionNotes = null) =>
        WithDbAsync(db => new ProjectTaskService(db, new ProjectWorkspaceService(db))
            .ReviewAsync(seed.ProjectId, seed.TaskId, userId, approve, CancellationToken.None, revisionNotes));

    private Task<ProjectTask> ReadTaskAsync(Scenario seed) =>
        WithDbAsync(db => db.ProjectTasks.AsNoTracking().SingleAsync(item => item.Id == seed.TaskId));

    private Task<StoredState> ReadStateAsync(Scenario seed) => WithDbAsync(async db =>
    {
        var task = await db.ProjectTasks.AsNoTracking().SingleAsync(item => item.Id == seed.TaskId);
        return new StoredState(task.Status, task.ApprovedAt, task.ApprovedByMemberId,
            task.RevisionNotes, task.ReturnedForRevisionAt,
            await db.Deliverables.CountAsync(item => item.ProjectId == seed.ProjectId),
            await db.ProjectActivities.CountAsync(item => item.ProjectId == seed.ProjectId),
            await db.TaskAssignments.CountAsync(item => item.ProjectId == seed.ProjectId && item.CompletedAt != null));
    });

    private async Task<Scenario> SeedAsync(ProjectTaskStatus status = ProjectTaskStatus.NotStarted,
        bool assignCoMember = true, bool assignLeader = false, DateTimeOffset? deadline = null)
    {
        await using var scope = NewScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var leader = await CreateUserAsync(users, "Leader");
        var member = await CreateUserAsync(users, "Assignee");
        var coMember = await CreateUserAsync(users, "Co-assignee");
        var outsider = await CreateUserAsync(users, "Outsider");
        var group = new ProjectGroup
        {
            Name = "F3 test group " + Guid.NewGuid().ToString("N"), CreatedById = leader.Id,
            RosterConfirmed = true
        };
        db.GroupMembers.AddRange(new[] { leader, member, coMember }.Select(user => new GroupMember
        {
            Group = group, UserId = user.Id, IsManager = user.Id == leader.Id, JoinedAt = RecordedAt
        }));
        var project = new Project
        {
            Group = group, Title = "F3 task evidence", Description = "Isolated task-submission regression scenario.",
            StartDate = new DateOnly(2000, 1, 1), TargetEndDate = new DateOnly(2099, 12, 31)
        };
        var leaderMember = new ProjectMember { Project = project, UserId = leader.Id, IsLeader = true, JoinedAt = RecordedAt };
        var assignedMember = new ProjectMember { Project = project, UserId = member.Id, JoinedAt = RecordedAt };
        var coAssignedMember = new ProjectMember { Project = project, UserId = coMember.Id, JoinedAt = RecordedAt };
        db.ProjectMembers.AddRange(leaderMember, assignedMember, coAssignedMember);
        await db.SaveChangesAsync();
        var task = new ProjectTask
        {
            ProjectId = project.Id, Title = "Prepare the task deliverable", Description = "Submit evidence, then request review.",
            Deadline = deadline ?? FutureDeadline, Status = status,
            ApprovedAt = status == ProjectTaskStatus.Done ? RecordedAt : null,
            ApprovedByMemberId = status == ProjectTaskStatus.Done ? leaderMember.Id : null
        };
        db.ProjectTasks.Add(task);
        await db.SaveChangesAsync();
        var assignees = new List<ProjectMember> { assignedMember };
        if (assignCoMember) assignees.Add(coAssignedMember);
        if (assignLeader) assignees.Add(leaderMember);
        db.TaskAssignments.AddRange(assignees.Select(assignee => new TaskAssignment
        {
            ProjectId = project.Id, ProjectTaskId = task.Id, ProjectMemberId = assignee.Id,
            AssignedAt = RecordedAt, CompletedAt = status == ProjectTaskStatus.Done ? RecordedAt : null
        }));
        await db.SaveChangesAsync();
        return new(project.Id, task.Id, leader.Id, member.Id, coMember.Id, outsider.Id,
            leaderMember.Id, assignedMember.Id, coAssignedMember.Id);
    }

    private static async Task<ApplicationUser> CreateUserAsync(UserManager<ApplicationUser> users, string label)
    {
        var id = Guid.NewGuid().ToString("N");
        var email = "f3-" + id + "@example.test";
        var user = new ApplicationUser
        {
            Id = id, UserName = email, Email = email, EmailConfirmed = true, FullName = label + " " + id
        };
        var result = await users.CreateAsync(user);
        Assert.That(result.Succeeded, Is.True,
            string.Join("; ", result.Errors.Select(error => error.Code + ": " + error.Description)));
        return user;
    }

    private async Task AddHistoricalEvidenceAsync(Scenario seed, int? taskId, int submitterId)
    {
        await WithDbAsync(async db =>
        {
            db.Deliverables.Add(new Deliverable
            {
                ProjectId = seed.ProjectId, ProjectTaskId = taskId, SubmittedByMemberId = submitterId,
                SubmittedAt = RecordedAt, LinkUrl = "https://example.test/historical-task-evidence",
                DeadlineAtSubmission = taskId.HasValue ? FutureDeadline : null
            });
            await db.SaveChangesAsync();
        });
    }

    private static SubmitDeliverableInput LinkInput(int? taskId) =>
        new() { TaskId = taskId, LinkUrl = "https://example.test/teamtrack/evidence" };

    private static SubmitDeliverableInput FileInput(int taskId, MemoryStream source) => new()
    {
        TaskId = taskId, File = new FormFile(source, 0, source.Length, "File", "evidence.txt")
    };

    private string[] StoredFiles() => Directory.Exists(uploadRoot)
        ? Directory.GetFiles(uploadRoot, "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal).ToArray()
        : [];

    private void RequireGeneratedResources()
    {
        if (resourceNonce == Guid.Empty || databaseName != DatabasePrefix + resourceNonce.ToString("N")
            || uploadRoot != Path.Combine(Path.GetTempPath(), UploadPrefix + resourceNonce.ToString("N")))
        {
            throw new InvalidOperationException("Refusing to modify resources not generated by this fixture.");
        }
    }

    private sealed class TestWebEnvironment(string contentRoot) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = typeof(ContributionService).Assembly.GetName().Name!;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRoot;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoEmailSender : IEmailSender
    {
        public Task SendEmailAsync(string email, string subject, string htmlMessage) => Task.CompletedTask;
    }

    private sealed class MemoryTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FailingUpload : IFormFile
    {
        public string ContentType => "text/plain";
        public string ContentDisposition => string.Empty;
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public long Length => 3;
        public string Name => "File";
        public string FileName => "partial-evidence.txt";
        public Stream OpenReadStream() => throw new NotSupportedException();
        public void CopyTo(Stream target) => throw new IOException("Injected upload read failure.");
        public async Task CopyToAsync(Stream target, CancellationToken cancellationToken = default)
        {
            await target.WriteAsync(new byte[] { 1 }, cancellationToken);
            throw new IOException("Injected upload read failure after a partial write.");
        }
    }

    private sealed class FailDeliverableSaveInterceptor : SaveChangesInterceptor
    {
        public int? ProjectId { get; set; }
        public int? ReturnProjectId { get; set; }
        public bool WasTriggered { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (ProjectId is int projectId && eventData.Context is { } db
                && db.ChangeTracker.Entries<Deliverable>().Any(entry =>
                    entry.State == EntityState.Added && entry.Entity.ProjectId == projectId))
            {
                WasTriggered = true;
                throw new DbUpdateException("Injected failure before saving task evidence.");
            }
            if (ReturnProjectId is int returnProjectId && eventData.Context is { } returnDb
                && returnDb.ChangeTracker.Entries<ProjectActivity>().Any(entry =>
                    entry.State == EntityState.Added && entry.Entity.ProjectId == returnProjectId
                    && entry.Entity.EventType == "TaskReturned"))
            {
                WasTriggered = true;
                throw new DbUpdateException("Injected failure before saving revision instructions.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed record Scenario(int ProjectId, int TaskId, string LeaderUserId, string MemberUserId,
        string CoMemberUserId, string OutsiderUserId, int LeaderId, int MemberId, int CoMemberId);

    private sealed record StoredState(ProjectTaskStatus Status, DateTimeOffset? ApprovedAt,
        int? ApprovedByMemberId, string? RevisionNotes, DateTimeOffset? ReturnedForRevisionAt,
        int DeliverableCount, int ActivityCount, int CompletedAssignmentCount);
}

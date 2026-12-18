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
    public async Task SubmitLink_AssigneeRecordsTaskEvidenceWithoutCompletingOrSendingTheTaskForReview(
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
            Assert.That(task.Status, Is.EqualTo(startingStatus));
            Assert.That(task.ApprovedAt, Is.Null);
            Assert.That(completedAssignments, Is.Zero);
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
        var returned = await ReviewAsync(seed, seed.LeaderUserId, approve: false);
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
        var result = await ReviewAsync(seed, seed.MemberUserId, approve);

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

    private AsyncServiceScope NewScope() =>
        (provider ?? throw new InvalidOperationException("Test services are unavailable.")).CreateAsyncScope();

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

    private Task<TaskResult> ReviewAsync(Scenario seed, string userId, bool approve) =>
        WithDbAsync(db => new ProjectTaskService(db, new ProjectWorkspaceService(db))
            .ReviewAsync(seed.ProjectId, seed.TaskId, userId, approve, CancellationToken.None));

    private Task<ProjectTask> ReadTaskAsync(Scenario seed) =>
        WithDbAsync(db => db.ProjectTasks.AsNoTracking().SingleAsync(item => item.Id == seed.TaskId));

    private Task<StoredState> ReadStateAsync(Scenario seed) => WithDbAsync(async db =>
    {
        var task = await db.ProjectTasks.AsNoTracking().SingleAsync(item => item.Id == seed.TaskId);
        return new StoredState(task.Status, task.ApprovedAt, task.ApprovedByMemberId,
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

    private sealed class FailDeliverableSaveInterceptor : SaveChangesInterceptor
    {
        public int? ProjectId { get; set; }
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
            return ValueTask.FromResult(result);
        }
    }

    private sealed record Scenario(int ProjectId, int TaskId, string LeaderUserId, string MemberUserId,
        string CoMemberUserId, string OutsiderUserId, int LeaderId, int MemberId, int CoMemberId);

    private sealed record StoredState(ProjectTaskStatus Status, DateTimeOffset? ApprovedAt,
        int? ApprovedByMemberId, int DeliverableCount, int ActivityCount, int CompletedAssignmentCount);
}

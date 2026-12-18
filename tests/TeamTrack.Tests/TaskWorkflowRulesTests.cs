using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using TeamTrack.Data;
using TeamTrack.Data.Migrations;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class TaskWorkflowRulesTests
{
    [TestCase(ProjectTaskStatus.NotStarted, ProjectTaskStatus.NotStarted)]
    [TestCase(ProjectTaskStatus.NotStarted, ProjectTaskStatus.InProgress)]
    [TestCase(ProjectTaskStatus.NotStarted, ProjectTaskStatus.ForReview)]
    [TestCase(ProjectTaskStatus.InProgress, ProjectTaskStatus.NotStarted)]
    [TestCase(ProjectTaskStatus.InProgress, ProjectTaskStatus.InProgress)]
    [TestCase(ProjectTaskStatus.InProgress, ProjectTaskStatus.ForReview)]
    public void CanChangeStatus_BeforeAnySubmission_AllowsOpenWorkflowChoices(
        ProjectTaskStatus current, ProjectTaskStatus requested)
    {
        // Arrange
        const bool hasSubmittedWork = false;

        // Act
        var allowed = TaskWorkflowRules.CanChangeStatus(current, requested, hasSubmittedWork);

        // Assert
        Assert.That(allowed, Is.True);
    }

    [TestCase(ProjectTaskStatus.NotStarted)]
    [TestCase(ProjectTaskStatus.InProgress)]
    public void CanChangeStatus_AfterAnySubmission_CannotResetTheTaskToNotStarted(ProjectTaskStatus current)
    {
        // Arrange: submissions by any assignee are evidence that work has started.
        const bool hasSubmittedWork = true;

        // Act
        var allowed = TaskWorkflowRules.CanChangeStatus(current, ProjectTaskStatus.NotStarted, hasSubmittedWork);

        // Assert
        Assert.That(allowed, Is.False);
    }

    [TestCase(ProjectTaskStatus.NotStarted, ProjectTaskStatus.InProgress)]
    [TestCase(ProjectTaskStatus.NotStarted, ProjectTaskStatus.ForReview)]
    [TestCase(ProjectTaskStatus.InProgress, ProjectTaskStatus.InProgress)]
    [TestCase(ProjectTaskStatus.InProgress, ProjectTaskStatus.ForReview)]
    public void CanChangeStatus_AfterAnySubmission_StillAllowsProgressAndReview(
        ProjectTaskStatus current, ProjectTaskStatus requested)
    {
        // Arrange
        const bool hasSubmittedWork = true;

        // Act
        var allowed = TaskWorkflowRules.CanChangeStatus(current, requested, hasSubmittedWork);

        // Assert
        Assert.That(allowed, Is.True);
    }

    [TestCase(ProjectTaskStatus.NotStarted, false)]
    [TestCase(ProjectTaskStatus.NotStarted, true)]
    [TestCase(ProjectTaskStatus.InProgress, false)]
    [TestCase(ProjectTaskStatus.InProgress, true)]
    public void CanChangeStatus_AssigneeCannotBypassLeaderApprovalBySelectingDone(
        ProjectTaskStatus current, bool hasSubmittedWork)
    {
        // Arrange
        const ProjectTaskStatus requested = ProjectTaskStatus.Done;

        // Act
        var allowed = TaskWorkflowRules.CanChangeStatus(current, requested, hasSubmittedWork);

        // Assert
        Assert.That(allowed, Is.False);
    }

    [TestCase(ProjectTaskStatus.ForReview, ProjectTaskStatus.InProgress, false)]
    [TestCase(ProjectTaskStatus.ForReview, ProjectTaskStatus.InProgress, true)]
    [TestCase(ProjectTaskStatus.ForReview, ProjectTaskStatus.ForReview, false)]
    [TestCase(ProjectTaskStatus.ForReview, ProjectTaskStatus.Done, true)]
    [TestCase(ProjectTaskStatus.Done, ProjectTaskStatus.NotStarted, true)]
    [TestCase(ProjectTaskStatus.Done, ProjectTaskStatus.InProgress, false)]
    [TestCase(ProjectTaskStatus.Done, ProjectTaskStatus.ForReview, true)]
    [TestCase(ProjectTaskStatus.Done, ProjectTaskStatus.Done, false)]
    public void CanChangeStatus_ReviewAndCompletedTasksRemainLockedForMemberStatusActions(
        ProjectTaskStatus current, ProjectTaskStatus requested, bool hasSubmittedWork)
    {
        // Arrange: returning a review is a separate leader action, not a member status update.
        var currentStatus = current;

        // Act
        var allowed = TaskWorkflowRules.CanChangeStatus(currentStatus, requested, hasSubmittedWork);

        // Assert: even a same-status request cannot reopen the task through this action.
        Assert.That(allowed, Is.False);
    }

    [TestCase((ProjectTaskStatus)(-1), ProjectTaskStatus.InProgress)]
    [TestCase((ProjectTaskStatus)int.MaxValue, ProjectTaskStatus.ForReview)]
    [TestCase(ProjectTaskStatus.NotStarted, (ProjectTaskStatus)(-1))]
    [TestCase(ProjectTaskStatus.InProgress, (ProjectTaskStatus)int.MaxValue)]
    public void CanChangeStatus_UnknownStatusesAreRejected(
        ProjectTaskStatus current, ProjectTaskStatus requested)
    {
        // Arrange
        const bool hasSubmittedWork = false;

        // Act
        var allowed = TaskWorkflowRules.CanChangeStatus(current, requested, hasSubmittedWork);

        // Assert
        Assert.That(allowed, Is.False);
    }

    [TestCase(0, true)]
    [TestCase(999, true)]
    [TestCase(1000, true)]
    [TestCase(1001, false)]
    public void AreRevisionNotesValid_EnforcesThePersistedFeedbackLength(int length, bool expected)
    {
        // Arrange
        var notes = new string('n', length);

        // Act
        var valid = TaskWorkflowRules.AreRevisionNotesValid(notes);

        // Assert
        Assert.That(valid, Is.EqualTo(expected));
    }

    [Test]
    public void AreRevisionNotesValid_AllowsOmittedOptionalFeedback()
    {
        // Arrange
        string? notes = null;

        // Act
        var valid = TaskWorkflowRules.AreRevisionNotesValid(notes);

        // Assert
        Assert.That(valid, Is.True);
    }

    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase(" \t\r\n\u2003 ", null)]
    [TestCase("  Please add your sources.  ", "Please add your sources.")]
    [TestCase("\nFix the heading.\nKeep the screenshot.\r\n", "Fix the heading.\nKeep the screenshot.")]
    public void NormalizeRevisionNotes_TrimsEdgesWithoutChangingMeaningfulInternalText(
        string? input, string? expected)
    {
        // Arrange
        var notes = input;

        // Act
        var normalized = TaskWorkflowRules.NormalizeRevisionNotes(notes);

        // Assert
        Assert.That(normalized, Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AreRevisionNotesValid_ChecksOriginalLengthBeforeWhitespaceNormalization(bool whitespaceOnly)
    {
        // Arrange: both raw inputs exceed the limit even though normalization would shorten them.
        var notes = whitespaceOnly
            ? new string(' ', TaskWorkflowRules.MaxRevisionNotesLength + 1)
            : " " + new string('n', TaskWorkflowRules.MaxRevisionNotesLength) + " ";

        // Act
        var valid = TaskWorkflowRules.AreRevisionNotesValid(notes);
        var normalized = TaskWorkflowRules.NormalizeRevisionNotes(notes);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(valid, Is.False);
            Assert.That(normalized?.Length ?? 0, Is.LessThanOrEqualTo(TaskWorkflowRules.MaxRevisionNotesLength));
        });
    }

    [TestCase(nameof(ProjectTask.RevisionNotes), "nvarchar(1000)")]
    [TestCase(nameof(ProjectTask.ReturnedForRevisionAt), "datetimeoffset")]
    public void RevisionFields_RuntimeModelAndMigrationTargetAgreeOnOptionalStorage(
        string propertyName, string expectedStoreType)
    {
        // Arrange: inspecting EF metadata does not open a connection or update a database.
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=localhost;Database=MetadataOnly;Integrated Security=True;TrustServerCertificate=True")
            .Options);
        var entity = db.Model.FindEntityType(typeof(ProjectTask))!;
        var migratedEntity = new TaskRevisionNotes().TargetModel.FindEntityType(typeof(ProjectTask).FullName!)!;

        // Act
        var runtime = entity.FindProperty(propertyName)!;
        var migrated = migratedEntity.FindProperty(propertyName)!;

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(runtime.IsNullable, Is.True);
            Assert.That(migrated.IsNullable, Is.True);
            Assert.That(runtime.GetColumnType(), Is.EqualTo(expectedStoreType));
            Assert.That(migrated.GetColumnType(), Is.EqualTo(expectedStoreType));
            Assert.That(runtime.ClrType, Is.EqualTo(migrated.ClrType));
            if (propertyName == nameof(ProjectTask.RevisionNotes))
            {
                Assert.That(runtime.GetMaxLength(), Is.EqualTo(TaskWorkflowRules.MaxRevisionNotesLength));
                Assert.That(migrated.GetMaxLength(), Is.EqualTo(TaskWorkflowRules.MaxRevisionNotesLength));
            }
        });
    }

    [Test]
    public void RevisionMigration_OnlyAddsOptionalFeedbackColumnsWithoutReplacingExistingData()
    {
        // Arrange
        var migration = new TaskRevisionNotes();

        // Act
        var operations = migration.UpOperations;
        var columns = operations.OfType<AddColumnOperation>().ToArray();

        // Assert: this update must not drop tables, rewrite data, or make old task rows invalid.
        Assert.Multiple(() =>
        {
            Assert.That(operations, Has.Count.EqualTo(2));
            Assert.That(columns, Has.Length.EqualTo(2));
            Assert.That(columns.Select(column => column.Name), Is.EquivalentTo(new[]
            {
                nameof(ProjectTask.RevisionNotes), nameof(ProjectTask.ReturnedForRevisionAt)
            }));
            Assert.That(columns.All(column => column.Table == "ProjectTasks" && column.IsNullable), Is.True);
            Assert.That(columns.All(column => column.DefaultValue is null && column.DefaultValueSql is null), Is.True);
        });
    }
}

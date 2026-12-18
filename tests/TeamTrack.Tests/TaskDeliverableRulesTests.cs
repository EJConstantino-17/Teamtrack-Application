using Microsoft.AspNetCore.Http;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class TaskDeliverableRulesTests
{
    [TestCase(ProjectTaskStatus.NotStarted, true)]
    [TestCase(ProjectTaskStatus.InProgress, true)]
    [TestCase(ProjectTaskStatus.ForReview, false)]
    [TestCase(ProjectTaskStatus.Done, false)]
    [TestCase((ProjectTaskStatus)(-1), false)]
    [TestCase((ProjectTaskStatus)int.MaxValue, false)]
    public void CanSubmit_OnlyOpenWorkAcceptsAdditionalDeliverables(
        ProjectTaskStatus status, bool expected)
    {
        // Arrange: the shared task status includes the leader's review boundary.
        var currentStatus = status;

        // Act
        var allowed = TaskDeliverableRules.CanSubmit(currentStatus);

        // Assert: unrecognized values must not reopen a reviewed task.
        Assert.That(allowed, Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \t\r\n")]
    public void ValidateInput_WithoutAFileOrMeaningfulLink_IdentifiesBothFields(string? link)
    {
        // Arrange
        var input = new SubmitDeliverableInput { TaskId = 7, LinkUrl = link };

        // Act
        var errors = TaskDeliverableRules.ValidateInput(input);

        // Assert: both controls can display the shared choice error in the expanded task.
        Assert.That(errors.Any(error =>
            error.MemberNames.Contains(nameof(SubmitDeliverableInput.File))
            && error.MemberNames.Contains(nameof(SubmitDeliverableInput.LinkUrl))), Is.True);
    }

    [Test]
    public void ValidateInput_WithBothSubmissionMethods_DoesNotSilentlyDiscardOne()
    {
        // Arrange
        var input = new SubmitDeliverableInput
        {
            TaskId = 7,
            File = FileOfLength(10),
            LinkUrl = "https://example.test/team-output"
        };

        // Act
        var errors = TaskDeliverableRules.ValidateInput(input);

        // Assert
        Assert.That(errors.Any(error =>
            error.MemberNames.Contains(nameof(SubmitDeliverableInput.File))
            && error.MemberNames.Contains(nameof(SubmitDeliverableInput.LinkUrl))), Is.True);
    }

    [TestCase(-1L, false)]
    [TestCase(0L, false)]
    [TestCase(1L, true)]
    [TestCase((long)SubmitDeliverableInput.MaxFileBytes, true)]
    [TestCase((long)SubmitDeliverableInput.MaxFileBytes + 1, false)]
    [TestCase(long.MaxValue, false)]
    public void ValidateInput_FileSizeBoundaries_AreCheckedByTheSharedServiceValidator(
        long length, bool expectedValid)
    {
        // Arrange
        var input = new SubmitDeliverableInput { TaskId = 7, File = FileOfLength(length) };

        // Act
        var errors = TaskDeliverableRules.ValidateInput(input);

        // Assert: callers outside MVC must receive the same size policy as the form.
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
        if (!expectedValid)
        {
            Assert.That(errors.Any(error =>
                error.MemberNames.Contains(nameof(SubmitDeliverableInput.File))), Is.True);
        }
    }

    [Test]
    public void ValidateInput_FileAndWhitespaceLink_AreTreatedAsOneSubmissionMethod()
    {
        // Arrange
        var input = new SubmitDeliverableInput
        {
            TaskId = 7,
            File = FileOfLength(10),
            LinkUrl = " \t\r\n"
        };

        // Act
        var errors = TaskDeliverableRules.ValidateInput(input);

        // Assert
        Assert.That(errors, Is.Empty);
    }

    [TestCase(0, true)]
    [TestCase(999, true)]
    [TestCase(1000, true)]
    [TestCase(1001, false)]
    public void ValidateInput_NotesLength_UsesPropertyValidationAsWellAsCrossFieldValidation(
        int length, bool expectedValid)
    {
        // Arrange
        var input = new SubmitDeliverableInput
        {
            TaskId = 7,
            LinkUrl = "https://example.test/team-output",
            Notes = new string('n', length)
        };

        // Act
        var errors = TaskDeliverableRules.ValidateInput(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
        if (!expectedValid)
        {
            Assert.That(errors.Any(error =>
                error.MemberNames.Contains(nameof(SubmitDeliverableInput.Notes))), Is.True);
        }
    }

    [TestCase(2048, true)]
    [TestCase(2049, false)]
    public void ValidateInput_LinkLength_IsRejectedBeforeExceedingThePersistedColumn(
        int length, bool expectedValid)
    {
        // Arrange
        const string prefix = "https://example.test/";
        var input = new SubmitDeliverableInput
        {
            TaskId = 7,
            LinkUrl = prefix + new string('a', length - prefix.Length)
        };

        // Act
        var errors = TaskDeliverableRules.ValidateInput(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
        if (!expectedValid)
        {
            Assert.That(errors.Any(error =>
                error.MemberNames.Contains(nameof(SubmitDeliverableInput.LinkUrl))), Is.True);
        }
    }

    [TestCase("https://example.test/output")]
    [TestCase("http://example.test/output")]
    [TestCase("  https://example.test/output?revision=2#summary  ")]
    public void ValidateInput_AbsoluteWebLinks_AreAccepted(string link)
    {
        // Arrange
        var input = new SubmitDeliverableInput { TaskId = 7, LinkUrl = link };

        // Act
        var errors = TaskDeliverableRules.ValidateInput(input);

        // Assert
        Assert.That(errors, Is.Empty);
    }

    [TestCase("/relative/output")]
    [TestCase("www.example.test/output")]
    [TestCase("ftp://example.test/output")]
    [TestCase("javascript:alert(1)")]
    [TestCase("data:text/html,output")]
    [TestCase("https://user:password@example.test/output")]
    public void ValidateInput_NonWebOrCredentialBearingLinks_AreRejected(string link)
    {
        // Arrange
        var input = new SubmitDeliverableInput { TaskId = 7, LinkUrl = link };

        // Act
        var errors = TaskDeliverableRules.ValidateInput(input);

        // Assert
        Assert.That(errors.Any(error =>
            error.MemberNames.Contains(nameof(SubmitDeliverableInput.LinkUrl))), Is.True);
    }

    [TestCase(-1L, false)]
    [TestCase(0L, false)]
    [TestCase(1L, true)]
    public void TaskHistory_Lateness_UsesTheExactDeadlineBoundary(long ticksFromDeadline, bool expected)
    {
        // Arrange
        var deadline = new DateTimeOffset(2026, 12, 19, 18, 0, 0, TimeSpan.FromHours(8));
        var submission = Submission(deadline.AddTicks(ticksFromDeadline), deadline);

        // Act
        var late = submission.IsLate;

        // Assert: submitting at the deadline is on time; the next tick is late.
        Assert.That(late, Is.EqualTo(expected));
    }

    [Test]
    public void TaskHistory_Lateness_ComparesInstantsAcrossUtcAndPhilippineOffsets()
    {
        // Arrange
        var localDeadline = new DateTimeOffset(2026, 12, 19, 18, 0, 0, TimeSpan.FromHours(8));
        var submission = Submission(localDeadline.ToUniversalTime(), localDeadline);

        // Act
        var late = submission.IsLate;

        // Assert: 10:00 UTC and 18:00 Philippine time are the same instant.
        Assert.That(late, Is.False);
    }

    [Test]
    public void TaskHistory_WithoutRecordedDeadline_DoesNotInventALatenessResult()
    {
        // Arrange: old contribution records can have no deadline snapshot.
        var submission = Submission(DateTimeOffset.UtcNow, deadline: null);

        // Act
        var late = submission.IsLate;

        // Assert
        Assert.That(late, Is.Null);
    }

    private static IFormFile FileOfLength(long length) =>
        new FormFile(Stream.Null, 0, length, "Deliverable.File", "deliverable.txt");

    private static TaskDeliverableItem Submission(DateTimeOffset submittedAt, DateTimeOffset? deadline) =>
        new(11, "Student", true, "deliverable.txt", null, null, submittedAt, deadline);
}

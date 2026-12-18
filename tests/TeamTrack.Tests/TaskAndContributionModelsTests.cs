using TeamTrack.Models;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class TaskAndContributionModelsTests
{
    private static readonly DateTimeOffset Deadline =
        new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [TestCase(ProjectTaskStatus.NotStarted, "Not started")]
    [TestCase(ProjectTaskStatus.InProgress, "In progress")]
    [TestCase(ProjectTaskStatus.ForReview, "For review")]
    [TestCase(ProjectTaskStatus.Done, "Done")]
    public void StatusLabel_ForEveryTaskStatus_ReturnsExpectedText(
        ProjectTaskStatus status,
        string expected)
    {
        // Arrange
        var task = new TaskListItem(
            Id: 1,
            Title: "Homepage layout",
            Description: null,
            Priority: "High",
            Deadline: Deadline,
            Status: status,
            Assignees: new[] { "Student" },
            AssignedToMe: true);

        // Act
        var result = task.StatusLabel;

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void IsLate_WhenThereIsNoDeadline_ReturnsNull()
    {
        // Arrange
        var submission = CreateSubmission(Deadline, deadline: null);

        // Act
        var result = submission.IsLate;

        // Assert
        Assert.That(result, Is.Null);
    }

    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, true)]
    public void IsLate_AroundDeadlineBoundary_ReturnsExpectedResult(
        int secondsFromDeadline,
        bool expected)
    {
        // Arrange
        var submission = CreateSubmission(
            Deadline.AddSeconds(secondsFromDeadline),
            Deadline);

        // Act
        var result = submission.IsLate;

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void MemberContribution_CountsOnlyApplicableCompletionAndDeadlineResults()
    {
        // Arrange
        var tasks = new[]
        {
            new ContributionTask("Done", Deadline.AddDays(-2), Deadline.AddDays(-1)),
            new ContributionTask("Open", Deadline.AddDays(-1), null)
        };
        var submissions = new[]
        {
            CreateSubmission(Deadline.AddSeconds(-1), Deadline),
            CreateSubmission(Deadline.AddSeconds(1), Deadline),
            CreateSubmission(Deadline, deadline: null)
        };
        var member = new MemberContribution("Student", IsRemoved: false, tasks, submissions);

        // Act
        var completed = member.CompletedCount;
        var onTime = member.OnTimeCount;
        var late = member.LateCount;

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.EqualTo(1));
            Assert.That(onTime, Is.EqualTo(1));
            Assert.That(late, Is.EqualTo(1));
        });
    }

    private static ContributionSubmission CreateSubmission(
        DateTimeOffset submittedAt,
        DateTimeOffset? deadline) =>
        new(
            Id: 1,
            TaskTitle: "Homepage layout",
            FileName: "homepage.png",
            LinkUrl: null,
            Notes: null,
            SubmittedAt: submittedAt,
            Deadline: deadline);
}

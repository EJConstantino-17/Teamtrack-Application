using TeamTrack.Models;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class DashboardModelsTests
{
    private static readonly DateTimeOffset ReferenceTime =
        new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    [Test]
    public void PercentComplete_WhenThereAreNoTasks_ReturnsZero()
    {
        // Arrange
        var dashboard = CreateDashboard(total: 0, completed: 0, overdue: 0);

        // Act
        var result = dashboard.PercentComplete;

        // Assert
        Assert.That(result, Is.Zero);
    }

    [TestCase(8, 1, 13)]
    [TestCase(8, 6, 75)]
    [TestCase(8, 8, 100)]
    public void PercentComplete_ForKnownTotals_ReturnsRoundedPercentage(
        int total,
        int completed,
        int expected)
    {
        // Arrange
        var dashboard = CreateDashboard(total, completed, overdue: 0);

        // Act
        var result = dashboard.PercentComplete;

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void Pending_SubtractsCompletedAndOverdueTasks()
    {
        // Arrange
        var dashboard = CreateDashboard(total: 8, completed: 5, overdue: 2);

        // Act
        var result = dashboard.Pending;

        // Assert
        Assert.That(result, Is.EqualTo(1));
    }

    [TestCase(30, "Just now")]
    [TestCase(60, "1 min ago")]
    [TestCase(3540, "59 min ago")]
    [TestCase(3600, "1 hour ago")]
    [TestCase(82800, "23 hours ago")]
    [TestCase(86400, "1 day ago")]
    [TestCase(172800, "2 days ago")]
    public void RelativeTime_AtDisplayBoundaries_ReturnsExpectedLabel(
        int elapsedSeconds,
        string expected)
    {
        // Arrange
        var activity = new DashboardActivity(
            "Student",
            "Updated the project.",
            ReferenceTime.AddSeconds(-elapsedSeconds));

        // Act
        var result = activity.RelativeTime(ReferenceTime);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void DisplayParts_WhenDescriptionContainsQuotedSubject_SplitsTheSubject()
    {
        // Arrange
        var activity = new DashboardActivity(
            "Student",
            "Edited task “Homepage layout” successfully.",
            ReferenceTime);

        // Act
        var result = activity.DisplayParts();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.Before, Is.EqualTo("edited task "));
            Assert.That(result.Subject, Is.EqualTo("Homepage layout"));
            Assert.That(result.After, Is.EqualTo(" successfully."));
        });
    }

    [Test]
    public void DisplayParts_WhenDescriptionHasNoQuotedSubject_ReturnsWholeSentence()
    {
        // Arrange
        var activity = new DashboardActivity("Student", "Created the project.", ReferenceTime);

        // Act
        var result = activity.DisplayParts();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.Before, Is.EqualTo("created the project."));
            Assert.That(result.Subject, Is.Null);
            Assert.That(result.After, Is.Empty);
        });
    }

    [Test]
    public void DisplayParts_WhenDescriptionIsEmpty_ReturnsEmptyParts()
    {
        // Arrange
        var activity = new DashboardActivity("Student", string.Empty, ReferenceTime);

        // Act
        var result = activity.DisplayParts();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.Before, Is.Empty);
            Assert.That(result.Subject, Is.Null);
            Assert.That(result.After, Is.Empty);
        });
    }

    private static ProjectDashboard CreateDashboard(int total, int completed, int overdue) =>
        new(
            ProjectId: 1,
            Title: "TeamTrack",
            GroupName: "Trailblazers",
            TargetEndDate: new DateOnly(2026, 12, 31),
            ProjectStatus: "Active",
            CanCreateTask: true,
            AsOf: ReferenceTime,
            Total: total,
            Completed: completed,
            Overdue: overdue,
            OverdueTasks: Array.Empty<DashboardTask>(),
            UpcomingTasks: Array.Empty<DashboardTask>(),
            RecentActivity: Array.Empty<DashboardActivity>());
}

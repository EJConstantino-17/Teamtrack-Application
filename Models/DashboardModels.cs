namespace TeamTrack.Models;

public record ProjectDashboard(
    int ProjectId, string Title, string GroupName, DateOnly TargetEndDate, string ProjectStatus,
    bool CanCreateTask, IReadOnlyList<DashboardProjectOption> Projects,
    int NotStarted, int InProgress, int ForReview, int Completed, int Overdue,
    IReadOnlyList<DashboardTask> OverdueTasks, IReadOnlyList<DashboardTask> UpcomingTasks,
    IReadOnlyList<DashboardTask> CompletedTasks, IReadOnlyList<DashboardActivity> RecentActivity)
{
    public int Total => NotStarted + InProgress + ForReview + Completed;
    public int Pending => Total - Completed - Overdue;
    public int PercentComplete => Total == 0 ? 0
        : (int)Math.Round(100m * Completed / Total, MidpointRounding.AwayFromZero);
}

public record DashboardProjectOption(int Id, string Title, string GroupName);

public record DashboardTask(string Title, DateTimeOffset Date, IReadOnlyList<string> Assignees);

public record DashboardActivity(string Actor, string Description, DateTimeOffset OccurredAt);

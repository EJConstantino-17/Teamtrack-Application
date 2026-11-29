namespace TeamTrack.Models;

public record ProjectDashboard(
    int ProjectId, string Title, string GroupName, DateOnly TargetEndDate, string ProjectStatus,
    bool CanCreateTask, string MemberName, bool IsLeader, DateTimeOffset AsOf,
    IReadOnlyList<DashboardProjectOption> Projects,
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

public record DashboardActivity(string Actor, string Description, DateTimeOffset OccurredAt)
{
    public string RelativeTime(DateTimeOffset now)
    {
        var elapsed = now - OccurredAt;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return "Just now";
        }

        if (elapsed < TimeSpan.FromHours(1))
        {
            return $"{(int)elapsed.TotalMinutes} min ago";
        }

        if (elapsed < TimeSpan.FromDays(1))
        {
            var hours = (int)elapsed.TotalHours;
            return hours == 1 ? "1 hour ago" : $"{hours} hours ago";
        }

        var days = (int)elapsed.TotalDays;
        return days == 1 ? "1 day ago" : $"{days} days ago";
    }

    public (string Before, string? Subject, string After) DisplayParts()
    {
        var sentence = Description.Length == 0
            ? Description
            : char.ToLowerInvariant(Description[0]) + Description[1..];
        var start = sentence.IndexOf('“');
        var end = sentence.LastIndexOf('”');
        return start >= 0 && end > start
            ? (sentence[..start], sentence[(start + 1)..end], sentence[(end + 1)..])
            : (sentence, null, "");
    }
}

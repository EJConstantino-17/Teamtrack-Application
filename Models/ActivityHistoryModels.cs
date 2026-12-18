using System.ComponentModel.DataAnnotations;

namespace TeamTrack.Models;

public sealed class ActivityHistoryFilter
{
    public int? MemberId { get; set; }

    [StringLength(60)]
    public string? EventType { get; set; }

    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
}

public record ActivityHistoryPage(
    int ProjectId, string ProjectTitle, ActivityHistoryFilter Filter,
    IReadOnlyList<ActivityMemberOption> Members, IReadOnlyList<string> EventTypes,
    IReadOnlyList<ActivityHistoryEntry> Entries, int Page, int TotalPages);

public record ActivityMemberOption(int Id, string Name, bool IsFormer);

public record ActivityHistoryEntry(string ActorName, string EventType, string Description, DateTimeOffset OccurredAt);

namespace TeamTrack.Models;

public record ProjectSidebarModel(int ProjectId, string Title, string GroupName, string MemberName,
    bool IsLeader, IReadOnlyList<ProjectSidebarOption> Projects);

public record ProjectSidebarOption(int Id, string Title, string GroupName);

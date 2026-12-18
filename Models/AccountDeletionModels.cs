namespace TeamTrack.Models;

public enum AccountDeletionBlockerKind
{
    TransferLeadership,
    CloseSoloProject,
    EvaluationOpen,
    ReassignTasks,
    TransferGroupManagement
}

public sealed record AccountDeletionBlocker(
    int ProjectId,
    string ProjectTitle,
    AccountDeletionBlockerKind Kind,
    string Message)
{
    public int? GroupId { get; init; }
}

// This is a read-only snapshot, not a new database entity.
public sealed record AccountProjectResponsibility(
    int ProjectId,
    string ProjectTitle,
    bool IsActiveMember,
    bool IsLeader,
    bool IsProjectClosed,
    int ActiveMemberCount,
    bool EvaluationOpen,
    int SoleUnfinishedTaskCount);

public sealed record AccountDeletionEligibility(
    bool AccountExists,
    bool RequirePassword,
    IReadOnlyList<AccountDeletionBlocker> Blockers)
{
    public bool CanDelete => AccountExists && Blockers.Count == 0;
}

public sealed record AccountDeletionRequest(bool ConfirmDeletion, string? Password);

public enum AccountDeletionStatus
{
    Succeeded,
    NotFound,
    ConfirmationRequired,
    InvalidPassword,
    Blocked,
    Conflict,
    Failed
}

public sealed record AccountDeletionResult(
    AccountDeletionStatus Status,
    IReadOnlyList<AccountDeletionBlocker>? Blockers = null);

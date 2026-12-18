using TeamTrack.Models;

namespace TeamTrack.Services;

public static class AccountDeletionRules
{
    public static IReadOnlyList<AccountDeletionBlocker> GetBlockers(
        IEnumerable<AccountProjectResponsibility> responsibilities)
    {
        var blockers = new List<AccountDeletionBlocker>();
        foreach (var project in responsibilities.OrderBy(item => item.ProjectId))
        {
            // Completed/archived projects and past memberships are historical records.
            // An elapsed target date alone does not close a project in TeamTrack.
            if (!project.IsActiveMember || project.IsProjectClosed)
            {
                continue;
            }

            if (project.IsLeader)
            {
                var solo = project.ActiveMemberCount <= 1;
                blockers.Add(new(project.ProjectId, project.ProjectTitle,
                    solo ? AccountDeletionBlockerKind.CloseSoloProject
                        : AccountDeletionBlockerKind.TransferLeadership,
                    solo ? "You are the only member. Complete or archive this project before deleting your account."
                        : "Transfer leadership to another active member before deleting your account."));
            }

            if (project.EvaluationOpen)
            {
                blockers.Add(new(project.ProjectId, project.ProjectTitle,
                    AccountDeletionBlockerKind.EvaluationOpen,
                    "Ask the project leader to close the open peer evaluation before you leave the team."));
            }

            if (project.SoleUnfinishedTaskCount > 0)
            {
                blockers.Add(new(project.ProjectId, project.ProjectTitle,
                    AccountDeletionBlockerKind.ReassignTasks,
                    $"You are the only active assignee of {project.SoleUnfinishedTaskCount} unfinished task(s). "
                        + "Ask the project leader to assign an active teammate or finish and approve the work first."));
            }
        }

        return blockers;
    }

    public static ApplicationUser CreateHistoryIdentity() => new()
    {
        // One distinct identity per deleted account preserves the unique (ProjectId, UserId) index.
        // This has no credentials or contact information and is never a registered login account.
        Id = Guid.NewGuid().ToString(),
        FullName = "Deleted member",
        UserName = null,
        NormalizedUserName = null,
        Email = null,
        NormalizedEmail = null,
        EmailConfirmed = false,
        PasswordHash = null,
        SecurityStamp = Guid.NewGuid().ToString(),
        ConcurrencyStamp = Guid.NewGuid().ToString(),
        PhoneNumber = null,
        PhoneNumberConfirmed = false,
        TwoFactorEnabled = false,
        LockoutEnabled = true,
        LockoutEnd = DateTimeOffset.MaxValue,
        AccessFailedCount = 0
    };
}

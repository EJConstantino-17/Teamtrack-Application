using TeamTrack.Models;

namespace TeamTrack.Services;

/// <summary>Recipient and lifecycle rules for code-based project invitations.</summary>
public static class ProjectInvitationRules
{
    private static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// The target date includes the whole Philippine calendar day. The next
    /// midnight is the exclusive cutoff, independent of the server's time zone.
    /// </summary>
    public static DateTimeOffset GetProjectDeadline(DateOnly targetEndDate)
    {
        // There is no representable next day after DateOnly.MaxValue.
        var localCutoff = targetEndDate == DateOnly.MaxValue
            ? targetEndDate.ToDateTime(TimeOnly.MaxValue)
            : targetEndDate.AddDays(1).ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(localCutoff, ProjectTaskService.DeadlineOffset).ToUniversalTime();
    }

    /// <summary>Returns no expiry when a new invitation would already be closed.</summary>
    public static DateTimeOffset? GetNewInvitationExpiry(DateOnly targetEndDate, DateTimeOffset now)
    {
        var deadline = GetProjectDeadline(targetEndDate);
        if (now >= deadline)
        {
            return null;
        }

        // Compare the remaining duration before adding days, including dates
        // near the end of the representable range.
        return deadline - now <= InvitationLifetime
            ? deadline
            : now.ToUniversalTime().Add(InvitationLifetime);
    }

    /// <summary>Also caps invitations issued before the deadline rule was added.</summary>
    public static DateTimeOffset? GetEffectiveExpiry(ProjectInvitation invitation)
    {
        if (invitation.ExpiresAt is not DateTimeOffset storedExpiry || invitation.Project is not { } project)
        {
            return null;
        }

        var deadline = GetProjectDeadline(project.TargetEndDate);
        return storedExpiry <= deadline ? storedExpiry.ToUniversalTime() : deadline;
    }

    public static bool MatchesRegisteredRecipient(ApplicationUser? account, string? email, string? userId) =>
        account is not null && !string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(userId)
        && !string.IsNullOrWhiteSpace(account.Email)
        && string.Equals(account.Id, userId, StringComparison.Ordinal)
        && string.Equals(account.Email, email, StringComparison.OrdinalIgnoreCase);

    // This flow requires both the secret invitation code and the signed-in recipient.
    // Old generic invitations cannot be used by arbitrary accounts.
    public static bool MatchesRecipient(ProjectInvitation invitation, string? email) =>
        !string.IsNullOrWhiteSpace(invitation.RecipientEmail) && !string.IsNullOrWhiteSpace(email)
        && string.Equals(invitation.RecipientEmail, email, StringComparison.OrdinalIgnoreCase);

    public static bool IsPending(ProjectInvitation invitation, DateTimeOffset now) =>
        invitation.AcceptedAt is null && invitation.RevokedAt is null
        && GetEffectiveExpiry(invitation) is DateTimeOffset expiresAt && expiresAt > now
        && invitation.Project is { CompletedAt: null, ArchivedAt: null };

    public static InvitationReviewState GetReviewState(
        ProjectInvitation invitation, DateTimeOffset now, bool alreadyMember,
        bool evaluationOpen, int memberCount, int memberLimit)
    {
        if (!IsPending(invitation, now))
        {
            var reason = invitation.AcceptedAt is not null ? "This invitation has already been accepted."
                : invitation.RevokedAt is not null ? "This invitation has been rejected or revoked."
                : invitation.Project is { } project && now >= GetProjectDeadline(project.TargetEndDate)
                    ? "The project deadline has passed. This invitation is no longer available."
                : invitation.ExpiresAt is null || invitation.ExpiresAt <= now
                    ? "This invitation has expired or is no longer available."
                : "This project is no longer accepting new members.";
            return new(false, false, reason);
        }

        if (alreadyMember)
        {
            return new(false, false, "You are already a member of this project.");
        }

        if (evaluationOpen)
        {
            return new(false, true, "Joining is paused while peer evaluation is open. You can reject the invitation or try again later.");
        }

        if (memberCount >= memberLimit)
        {
            return new(false, true, $"This project has reached its {memberLimit}-member limit. You can reject the invitation or try again later.");
        }

        return new(true, true, null);
    }
}

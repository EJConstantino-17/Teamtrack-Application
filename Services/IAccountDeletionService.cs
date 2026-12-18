using TeamTrack.Models;

namespace TeamTrack.Services;

public interface IAccountDeletionService
{
    Task<AccountDeletionEligibility> GetEligibilityAsync(string userId, CancellationToken ct = default);

    // The caller must obtain userId from the authenticated principal, never a posted form field.
    Task<AccountDeletionResult> DeleteAsync(
        string userId, AccountDeletionRequest request, CancellationToken ct = default);
}

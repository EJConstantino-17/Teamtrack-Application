using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;

namespace TeamTrack.Services;

public static class GroupLocks
{
    // The caller owns the transaction. Always acquire group locks before project
    // locks and account-row locks, including when more than one resource is used.
    public static Task LockAsync(ApplicationDbContext db, int groupId, CancellationToken ct = default) =>
        LockResourceAsync(db, $"TeamTrack:Group:{groupId}", ct);

    public static Task LockProjectAsync(ApplicationDbContext db, int projectId, CancellationToken ct = default) =>
        LockResourceAsync(db, $"TeamTrack:Project:{projectId}", ct);

    public static Task LockCreatorNamesAsync(ApplicationDbContext db, string creatorId, CancellationToken ct = default) =>
        LockResourceAsync(db, "TeamTrack:GroupNames:"
            + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(creatorId))), ct);

    private static async Task LockResourceAsync(ApplicationDbContext db, string resource, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Group operations require a database transaction.");
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = {resource},
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
            IF @result < 0 THROW 51001, 'The group is being updated. Please try again.', 1;
            """, ct);
    }
}

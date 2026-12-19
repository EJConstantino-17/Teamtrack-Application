# My Tracks — group-first workspaces

## Workflow

Sign in → My Tracks → Create group → expand the group → Create project. The group is saved even when it has no projects. The existing `Projects/Index` route is retained as the unified My Tracks home; the older `Groups/Index` route redirects to it. The invitation code/link form stays above the groups. The group cards use native HTML details/summary disclosure, with keyboard support and no JavaScript dependency. Group management is opened from a card, not a separate navigation item.

The group leader (stored as `GroupMember.IsManager`) can create projects in the confirmed, unarchived group. A project has its own leader, membership and lifecycle. The new project creator is its initial leader, and all current roster members are included once. The name is read-only on the project form; the title is focused. Group ID—not its display name—is used in authorization and project creation. The server rechecks permission, group status and roster under a transaction.

An ordinary roster member cannot create projects in that group. A project-only participant sees only their authorized projects. The group roster and private sibling projects stay hidden. A current roster member without projects sees an empty group. New groups start with the creator as the group leader and sole roster member. A group leader can invite teammates before or after creating projects. Accepting a group invitation adds the teammate to active projects with available seats and no open peer evaluation. Existing memberships and prior removals are preserved. Project-only invitations grant access to the named project alone.

## Group name rules

- Normalize outer and repeated Unicode whitespace. Compare names case-insensitively with the database's accent-, kana- and width-sensitive collation.
- An original creator cannot create a second group using the same normalized name. Offer a link to the existing group if it is still visible to that user.
- If the name matches a group the account joined, ask for explicit confirmation before creating a separate group. A separate group begins with only its creator.
- Unrelated creators may use the same label. Group IDs distinguish those records; never merge them or grant access because of a name match.
- A filtered unique database index plus server validation protects against concurrent duplicate creation. Existing legacy conflicts remain separate and can be renamed by their current leader.

## Archive, restore and account deletion

The group leader may archive a group only when **every project in it is already completed or archived**, even if the leader cannot view a particular project's content. The server performs the check under the group lock; it does not silently close a different project leader's work. Closed project records remain available to their existing authorized participants. Restoring the group allows future projects, but does not reopen completed or individually archived projects. Previously revoked invitations remain revoked.

If an old experimental version archived a group while a project was active, the group page explains that it must be restored and its active projects closed before re-archiving. It does not silently alter old project statuses. Such an inconsistency is also identified by the deployment preflight described below.

Leaving a group or confirming a group removal ends membership in every project in that group, including completed and archived projects. My Tracks lists the former group under **Archived groups** without project links. The group stays active for remaining members. Removing a member from Project details affects only that project.

The group leader must transfer management before leaving a shared group. A departing project leader passes leadership to the group leader if that person already belongs to the project. Otherwise, transfer active project leadership first. Close open peer evaluations and reassign unfinished tasks with no other assignee before departure. A blocked departure leaves all memberships intact. The last group member must close active projects before leaving. The account-deletion service includes the same checks and retains historical group/project references using the existing credential-less history identity. This preserves records; previously submitted free text and files can still contain personal information.

## Migration and existing groups

This feature reuses **exactly** the `20261218071500_ReusableGroups` migration and model snapshot from the earlier local experimental package; no second schema change is required for My Tracks. The migration adds permanent roster and name metadata, leaves existing group/project IDs and histories intact, and seeds legacy roster candidates. A group leader must confirm those candidates before creating new projects. Do not silently merge, rename or reopen old groups/projects.

If the old migration is already applied, keep it. Do not drop the database or reverse the migration just to install this UI. Check its actual history and schema before running the app. If older code wrote groups after that migration and some groups have missing normalized names or missing roster rows, stop and reconcile the existing data rather than guessing membership. If the migration is pending, back up the intended LocalDB database and then apply it normally. If a different migration or schema is found, review it with the team first.

## Testing

Ordinary NUnit tests:

```powershell
dotnet test .\tests\TeamTrack.Tests\TeamTrack.Tests.csproj --filter "TestCategory!=SqlServerIntegration"
```

The explicit SQL integration fixtures must use a server-only test connection; each creates and drops only its own randomly named database, not TeamTrack's application database:

```powershell
$env:TEAMTRACK_TEST_SQL_CONNECTION = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=True;TrustServerCertificate=True'
try {
    dotnet test .\tests\TeamTrack.Tests\TeamTrack.Tests.csproj --filter "FullyQualifiedName~GroupWorkspaceIntegrationTests|FullyQualifiedName~AccountDeletionIntegrationTests"
    if ($LASTEXITCODE -ne 0) { throw 'SQL tests failed.' }
} finally {
    Remove-Item Env:TEAMTRACK_TEST_SQL_CONNECTION -ErrorAction SilentlyContinue
}
```

If Node is installed: `node --test tests/js/groups.test.cjs`. These tests exercise roster selection and the key view markup, not a running Razor application. Complete the actual browser workflow after tests and the local database check. Cover empty groups, duplicate names, joined groups, project-only visibility, leader authorization, new project roster inclusion, invitation scope/expiry, closed-project archive/restore and account deletion.

# Account deletion and retained team history

## Problem fixed

The default Identity `DeletePersonalData` handler calls `UserManager.DeleteAsync` directly. In TeamTrack, `ProjectGroups.CreatedById` and `ProjectMembers.UserId` are required foreign keys to `AspNetUsers`, with `DeleteBehavior.NoAction`. A user who created a group or joined a project cannot be deleted with that default workflow. SQL Server reports an FK constraint failure.

Member IDs also connect assignments, deliverables, task approvals, evaluation submissions and ratings, invitations, and activity history. The existing migration makes activities append-only. Deleting the project graph or enabling a broad cascade would destroy shared team records.

## Account deletion policy

The authenticated account owner must explicitly confirm deletion and, when the account has a password, supply the correct current password. The user ID comes from the authenticated principal, never a form field. The POST rechecks eligibility inside the transaction; a previously eligible GET page is not an authorization decision.

For every project where the user is still an active member:

| Situation | Required action before deletion |
| --- | --- |
| Leader with other active teammates | Transfer leadership to an active teammate. |
| Only member and leader | Complete or archive the solo project. |
| Open peer evaluation | The leader must close the evaluation. This preserves the existing roster freeze. |
| Sole active assignee of an unfinished task | Assign an active teammate, or finish and approve the work. `ForReview` is still unfinished. |
| Co-assignee with another active, currently assigned teammate | Allowed, provided the other prerequisites are clear. The departing assignment is ended. |
| Past membership, completed project, or archived project | Historical responsibilities do not block deletion. |

An elapsed target date does not itself complete or archive a project. This follows the existing workspace lifecycle rules and is independent of the invitation expiry change.

Closing a solo project also removes its task and evaluation blockers from this account-deletion check. Existing team project permissions and evaluation visibility rules remain in effect.

## What is removed and what remains

Successful deletion removes the original Identity user row. Standard Identity cascading removes that user's stored role memberships, claims, external logins, and tokens. The original ID, login name, email, password hash, profile name, phone information, and security stamp are not kept on a usable account.

Where shared history requires a user reference, the service creates a separate, credential-less history identity with a new random ID and the display name `Deleted member`. It has no email, username, password, external login, role, claim, or token and is locked indefinitely. It is not created through normal account registration. Normal registration validation is unchanged.

There is one such history identity per deleted account, not one shared identity for every deleted person. This preserves the unique `(ProjectId, UserId)` constraint when multiple former teammates delete their accounts. It also preserves distinct historical member IDs.

The service moves the two direct user references to that history identity, marks remaining memberships as removed, and clears current leadership flags. Existing project, task, assignment, submission, rating, and activity IDs remain intact. Completed or closed-project assignments are retained as history. A new `AccountDeleted` event is appended for each membership that was still active; older activity rows are never edited or deleted.

**This feature deletes account access and profile credentials, not every historical occurrence of a person's information.** Existing activity descriptions can contain names, and shared comments, notes, documents, filenames, and invitation recipient addresses remain. The confirmation page explains this before deletion. This feature makes no claim of complete anonymization or compliance with any particular erasure law.

The group creator reference is retained as historical `Deleted member`. The fix does not automatically grant another person the right to reuse the original creator's group when creating new projects. Existing projects remain available to their remaining members; creating another project under that particular creator-owned group would need a separate group-ownership policy. Project leadership transfer remains the existing explicit action.

## Invitations and reused email addresses

Unaccepted, unrevoked invitations sent by the departing member, or addressed to the account's current email, are revoked before the account is removed. This includes otherwise expired invitations. A later new account with the same email does not inherit old memberships or those outstanding codes.

The existing invitation schema stores `RecipientEmail`, not a recipient user ID. Consequently, invitations addressed to earlier email addresses that the account no longer uses cannot reliably be associated with that account here. Recipient addresses are not cleared to null: old invitation logic treats null as a generic invitation.

Invitation parsing, display, deadline, and controller behavior are unchanged. One small guard is added to `ProjectWorkspaceService.InviteAsync`: it holds a shared lock on a known recipient's Identity row until the invitation transaction finishes. Since recipient email has no foreign key, this is necessary to prevent an already-validated invitation from being inserted after account deletion and escaping its revocation pass. If deletion wins first, the invitation guard finds no registered recipient and refuses the action. If invitation creation wins first, deletion observes the committed invitation or asks the user to refresh and retry with the new project dependency included.

## Transaction and session behavior

The service uses a fresh DI scope so its `ApplicationDbContext` and `UserManager` share one transaction, isolated from the page's tracked entities. It acquires the existing project application locks in ascending ID order, locks the original user row, then re-reads project dependencies and eligibility. If new project dependencies appear while locks are acquired, it requests a refresh instead of continuing with a stale check.

Moving history references, removing active participation, revoking invitations, and deleting Identity credentials all occur inside a serializable SQL Server transaction. An unsuccessful Identity result or database error prevents a successful commit. A blocked or unsuccessful request returns a readable result; the scoped transaction and context are disposed before the page displays it. Unexpected concurrency and database failures are logged without including the submitted password in application messages.

`SecurityStampValidatorOptions.ValidationInterval` is set to zero. Identity checks the account and security stamp on each subsequent authenticated request, so an old cookie in another browser is rejected after deletion rather than waiting for the default validation interval. This adds a database-backed account validation on authenticated requests. It does not retroactively cancel a request that was already running before deletion; database locks, fresh checks, and constraints protect the deletion transaction. Real concurrent SQL/HTTP behavior must be verified on the target server.

The page signs out the current session only after a successful service result and redirects to a confirmation page. Merely opening the deletion URL performs no deletion. Razor Pages antiforgery validation applies to its POST.

## Files and database setup

The change adds a local Identity page override, a success page, account-deletion models/rules/service, focused NUnit tests, and this document. `Program.cs` registers the service and configures cookie revalidation. `ProjectWorkspaceService.cs` receives only the recipient-lock guard described above. Existing application entities, foreign keys, migrations, package versions, and invitation views/deadline rules are unchanged.

No new migration or `database update` is required for this fix on the existing TeamTrack schema. The credential-less history identity uses nullable Identity username/email columns and the existing filtered unique indexes.

## Verification

First run the regular suite with a rebuild:

```powershell
dotnet test .\tests\TeamTrack.Tests\TeamTrack.Tests.csproj --filter "TestCategory!=SqlServerIntegration"
```

Unit/handler tests exercise policy and page orchestration. They cannot establish SQL Server FK, transaction, trigger, or real cookie middleware behavior.

The opt-in `AccountDeletionIntegrationTests` fixture uses SQL Server and applies the real migrations. It requires `TEAMTRACK_TEST_SQL_CONNECTION`. It creates its own randomly named `TeamTrackAccountDeletionTests_<guid>` database and drops only that generated database during cleanup. It does not read the app's connection string and must never be pointed at a production or shared server. Use a local development instance with create/drop database permissions.

Example for a local SQL Server LocalDB instance, only if LocalDB is installed on your computer:

```powershell
$env:TEAMTRACK_TEST_SQL_CONNECTION = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=True;TrustServerCertificate=True'
dotnet test .\tests\TeamTrack.Tests\TeamTrack.Tests.csproj --filter "FullyQualifiedName~AccountDeletionIntegrationTests"
Remove-Item Env:TEAMTRACK_TEST_SQL_CONNECTION
```

The fixture is explicit; the filtered run selects only those SQL integration cases. If they are skipped, read the NUnit output and the environment-variable setup: skipped tests do not prove that deletion works. Use your actual local instance name if it is not LocalDB. Do not paste database passwords into shared logs or commit connection settings.

### Required browser checks

Use disposable test accounts and test projects in your local app:

1. An unconnected test account can delete itself after correct password and confirmation.
2. A leader in an active team project sees a leadership-transfer blocker and remains signed in. After explicit transfer, with other blockers resolved, deletion succeeds and the remaining leader can still open the project.
3. A solo leader is blocked until the project is completed or archived. Existing historical project data is retained after deletion.
4. Wrong password, missing confirmation, unfinished sole assignments, and an open evaluation do not delete or partially remove the account.
5. A former creator/member with deliverables and a closed evaluation can delete their account; the remaining leader can still view permitted contribution/evaluation/activity records. Historical user labels show `Deleted member`.
6. Sign in to the same test account in two separate browser profiles. Delete in one. In the second, refresh a protected page and try opening/submitting project creation. The old session must be redirected to login, and no new project should be created for that deleted identity.
7. Try the old login credentials and any outstanding received invitation code. The old account must not sign in; revoked codes must remain unusable if the email is registered again as a new account.
8. Delete two eligible former members of the same test project. Both operations should succeed while preserving separate member-history records.

SQL integration tests cover the database workflow; a browser check covers rendering, real cookies, and antiforgery. Do not replace those checks with a successful build alone.

## Preparation limits

The patch is prepared from the supplied ZIP and the previously prepared local invitation/NUnit revision. The preparation environment has no .NET SDK or SQL Server, so no new build, NUnit pass result, actual account deletion, or browser-session result is claimed. The delivered validation record separately lists static/patch checks and work that must run on Windows before merging.

## Framework references

- [Default Identity delete handler](https://source.dot.net/Microsoft.AspNetCore.Identity.UI/Areas/Identity/Pages/V5/Account/Manage/DeletePersonalData.cshtml.cs.html)
- [Overriding selected Identity pages](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/scaffold-identity?view=aspnetcore-10.0)
- [EF Core transactions](https://learn.microsoft.com/en-us/ef/core/saving/transactions)
- [Security-stamp validation interval](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.identity.securitystampvalidatoroptions.validationinterval?view=aspnetcore-10.0)
- [NUnit adapter explicit-test selection](https://docs.nunit.org/articles/vs-test-adapter/Tips-And-Tricks.html#explicitmode)

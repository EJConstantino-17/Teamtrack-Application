# TeamTrack project invitation codes and review

## Intended user flow

1. A project leader enters an existing TeamTrack account's email or username in **Project details > Invite a teammate**.
   If that leader is also a current manager of the confirmed, unarchived group, they may explicitly select **Also add to this group's roster**. The default remains project-only.
2. Blank/whitespace input is rejected. An unknown email or username produces a clear registration message and no new invitation is created.
3. For a registered recipient, the leader receives a one-time invitation code and link. The existing email-sending behavior remains available.
4. The recipient signs in to that account and opens **My Tracks > Have an invitation code?**.
5. The recipient pastes the code or complete link and selects **Review invitation**.
6. The review displays the project's stored title, group, description, inviter, start/target dates, and effective invitation expiry in Philippine time (PHT, UTC+08:00).
7. **Accept** joins the project and, only when the preview explicitly includes it, the group roster for future projects. **Reject** invalidates that invitation's code/link without removing any existing memberships.

My Tracks has no received-invitation inbox, polling, or email-confirmation prompt in this revision. Code-based invitations require a signed-in matching account and the secret code, but do not add an email-confirmation requirement to the existing sign-in behavior.

The project description is the creator's actual stored text. Razor encodes it normally, and CSS preserves its line breaks; it is not rendered as raw HTML.

## Validation and access

The controller resolves the email/username to an existing account. The service also verifies the stored user ID and email before creating an invitation, preventing direct service callers from creating anonymous or unknown-recipient invitations. Only an active project leader can create one.

A code alone does not let another signed-in account inspect or answer a targeted invitation. Preview, acceptance, and rejection all require the recipient email to match the current authenticated account. Comparison ignores case but does not treat a blank target as a wildcard. Legacy invitations created with no recipient are therefore unavailable under this revised policy.

The parser accepts the existing 43-character base64url code or one code query value from a supported HTTP(S) or root-relative TeamTrack Projects/Join link. It preserves code case, caps raw input at 2048 characters, and rejects duplicate codes, credentials in URLs, and unexpected routes. A pasted link's external host is never followed; the app uses its own preview route.

POST actions retain the controller's authorization and antiforgery filters. Responses that contain invitation information are no-store. Reject runs under the same group-then-project locks used by acceptance and sets the existing RevokedAt field. It cannot overwrite accepted, expired, already-revoked, or closed-project invitations. It does not remove an existing project member or manufacture an activity actor for a non-member.

## Optional group membership

Project membership and group membership are separate. A project-only invitation never makes the recipient a reusable group member, including while a migrated group's roster awaits review. An invitation that includes group membership adds the recipient to future projects created from the group; it does not open other existing projects or give group-management or project-leadership privileges.

The sender must still be an active group manager when a group invitation is accepted. The group must be confirmed and unarchived, and its 12-member limit is checked again. Existing project members may receive this explicit group invitation without consuming a second place in the project. A full project therefore does not block a group invitation for someone already in that project; other invitation and evaluation restrictions still apply.

Removing or leaving a group revokes pending group invitations addressed to or issued by that member within the group. Older tokens cannot restore a removed group membership; a current manager must issue a new invitation. Archiving a group revokes its pending group invitations, and restoring it does not revive those tokens. Old invitation rows migrate with `IncludeGroupMembership = false`.

See [the reusable-groups guide](../groups/README.md) for roster review, management, and database migration steps.

## Invitation expiry and the project deadline

An invitation expires at the earlier of **seven days after it is created** or **the end of the project's Target end date in Philippine time (PHT, UTC+08:00)**. The target date includes that whole calendar day. The server uses midnight at the start of the following day as the exclusive cutoff: the invitation must still be before that instant to be accepted or rejected.

For example, a target end date of **20 December 2026** has a cutoff of **21 December 2026 at 00:00 PHT**, which is **20 December 2026 at 16:00 UTC**. At that instant and afterward, both Accept and Reject are unavailable. If the project deadline determines the expiry, the review shows **Dec 20, 2026 — end of day (PHT)** so the visible date stays the last permitted day. The HTML time element retains the exact exclusive cutoff instant. If the seven-day limit expires first, the review shows that expiry's date and time in PHT.

New invitations store the capped expiry, and the server also applies the project-deadline cap whenever it checks an existing invitation. A code created before this fix cannot remain usable beyond the project deadline just because its stored expiry is later. Preview, Accept, and Reject use the effective expiry, and POST requests recheck availability even if the recipient opened the page before the cutoff. Creating a new invitation at or after the project deadline is also refused.

This deadline rule applies to invitation creation and responses. Project and task permissions continue to use their existing lifecycle and task rules; passing this invitation cutoff does not automatically complete, archive, or make the entire workspace read-only.

## Existing project restrictions

- Invitations expire after at most seven days and cannot outlast the project deadline described above.
- The active team limit remains 12, including the leader.
- An active project member cannot receive another project-only invitation; an explicit group invitation is allowed when they have not joined that group.
- A full team blocks adding another project member. An open peer evaluation blocks Accept, while a pending invitation may still be rejected.
- Completed/archived projects, a passed project deadline, and used/expired/revoked invitations disable both review actions.
- Existing leadership transfer, removal, project lifecycle, task, and evaluation behavior remains outside this change.

The reusable-groups update includes a database migration for group rosters, names, and explicit invitation scope. No connection-string edit, package update, or global authentication change is included. The earlier NUnit project and solution configuration remain in place.

## Verification

Run from the project root:

```powershell
dotnet test .\tests\TeamTrack.Tests\TeamTrack.Tests.csproj --filter "TestCategory!=SqlServerIntegration"
```

Run the ordinary suite, including existing invitation/deadline and account-deletion cases. Then run the explicit SQL Server fixtures described in the reusable-groups guide. Earlier test results do not verify the new group behavior. Require successful local compilation and zero failed tests; review skipped tests instead of treating them as passes.

The revised C# code, Razor views, and NUnit suite were not compiled or executed in the preparation workspace because the .NET SDK and SQL Server are unavailable. Static checks and source review are not substitutes for an actual local build and database-backed app check.

The group selector adds `wwwroot/js/groups.js` with focused tests at `tests/js/groups.test.cjs`. It does not add received-invitation polling. The old inbox polling script belongs only to the superseded inbox revision.

### Manual checks before commit

Use test accounts and a project intended for testing. Use a normal browser session for the leader and Incognito or another profile for the recipient.

| Scenario | Expected result |
|---|---|
| Empty/whitespace recipient | Form or server validation; no invitation created |
| Unknown email/username | Registration message; no invitation created |
| Registered recipient | Code/link generated for that account |
| Registered account with unconfirmed email | May use its valid code; no confirmation prompt on My Tracks |
| Valid code pasted by the intended recipient | Review shows the actual project description and context |
| Same code pasted by another account | Generic invalid/not-your-account feedback; no project preview or membership change |
| Accept valid invitation | Recipient appears in Members and My Tracks |
| Reject a different pending invitation | Rejection persists; its code/link cannot be accepted later |
| Full project or open evaluation | Accept disabled/rejected; pending invitation may still be rejected |
| Closed project or used/expired/revoked invite | Both actions unavailable; no new membership |
| Project deadline falls before the seven-day expiry | Review shows the target date as end of day in PHT, and the invitation is capped at the following midnight |
| Seven-day expiry falls before the project deadline | Review shows the effective seven-day expiry date and time in PHT |
| Existing code has a stored expiry after the project deadline | The server caps its usable lifetime at the project deadline without requiring the code to be reissued |
| At or after the exclusive project-deadline cutoff | Both actions disabled; server rejects acceptance/rejection and new invitation creation |
| Review opened before the cutoff, then submitted after it | Server rechecks the deadline and refuses the stale action |

Stop the running app with Ctrl+C before changing files or rebuilding, then start it again with:

```powershell
dotnet run --project .\TeamTrack.csproj
```

For local testing, keep the app running and use the same computer for localhost links. Existing Development email pickup messages, when no SMTP host is configured, remain in obj/identity-email; actual delivery still depends on the existing email configuration.

The baseline's NU1902 dependency warning is unchanged and is not fixed by this feature.

# F3: tasks and task deliverables

## Workflow

Each task expands in the Tasks workspace. Its summary includes assignees, the deadline in Philippine time (UTC+08:00), its workflow status, and an additional Overdue badge when unfinished and past the deadline. Expand/collapse uses native details/summary and works with a keyboard or without JavaScript.

The project leader creates, assigns and edits tasks. Optional priority is available at creation and during edits. Existing assignment email delivery and the upcoming/overdue task reminders remain in use. Email delivery uses the application's existing email configuration; this feature adds no new notification provider.

A current assignee may submit one file (1 byte through 10 MiB, labeled 10 MB in the UI) OR an absolute HTTP/HTTPS link, with optional notes of up to 1,000 characters. The task comes from the authorized route, not a selectable project/task field. The service checks membership, current assignment, project scope and task state again under the existing project transaction/lock.

Saving a deliverable records the work without changing task status. Assignees can update Not started / In progress / For review. Status belongs to the shared task: all assignees should finish submitting before one of them sends it for review. Only the project leader can approve For review as Done, or return it to In progress for revision. Additional submissions are paused during For review and Done. Completed or archived projects are read-only. Passing a deadline alone does not block a submission: late work is recorded with the task deadline at submission time.

An assignee who is also the leader still submits only to assigned tasks and uses the review action to approve; the status selector does not offer Done. This retains the application's existing project-leader review policy.

## Submitted work and privacy

The expanded task shows its submission history. The project leader sees all its submissions; an ordinary member sees their own submissions only. This includes filenames, links, notes and timestamps as well as file downloads. Downloads continue through Contributions/Download with the existing access checks and attachment response.

Contributions remains the record/report view, with a View tasks link replacing the submission button. Historical project-level deliverables with a null task ID are preserved there. Existing files remain in App_Data/deliverables. No migration, database update, schema change, file relocation or removal of historical records is required by F3.

Old Contributions/Submit bookmarks redirect to Tasks. A form left open before this update also redirects without saving; its notice asks the user to select the file or enter the link again in the assigned task.

## Form behavior

Each task has its own file input, validation messages and DOM IDs. Forms use the Deliverable binding prefix; only the failed task receives server validation errors. Invalid submissions reopen that task and retain link/notes. File inputs must be selected again after an invalid response. Successful submissions and status/review actions redirect to the same expanded task to avoid accidental resubmission on refresh.

The browser checks empty/oversized files for each form independently. The server validates both input types and limits. CSRF protection and request-size limits remain on POST actions. The upload does not fetch URLs or execute submitted files.

## Tests

- TaskDeliverableRulesTests: 37 ordinary NUnit cases for submission states, input validity, limits and deadline boundaries.
- TaskDeliverableIntegrationTests: 47 explicit SQL Server cases for permissions, real persistence, rollback, history, privacy, controller behavior and review transitions. The fixture creates/drops only a uniquely named test database and uses its own temporary upload directory; it rejects a connection string naming the TeamTrack application catalog.
- tests/js/task-deliverables.test.cjs: 14 Node cases for independent upload controls and filtering.

Run the ordinary suite:

```powershell
dotnet test .\tests\TeamTrack.Tests\TeamTrack.Tests.csproj --filter "TestCategory!=SqlServerIntegration"
```

Run this feature's explicit SQL fixture against LocalDB using a server-only connection:

```powershell
$env:TEAMTRACK_TEST_SQL_CONNECTION = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=True;TrustServerCertificate=True'
try {
    dotnet test .\tests\TeamTrack.Tests\TeamTrack.Tests.csproj --filter "FullyQualifiedName~TaskDeliverableIntegrationTests"
    if ($LASTEXITCODE -ne 0) { throw 'F3 SQL tests failed. Stop before committing.' }
} finally {
    Remove-Item Env:TEAMTRACK_TEST_SQL_CONNECTION -ErrorAction SilentlyContinue
}
```

Run JavaScript behavior tests when Node is available:

```powershell
node --test .\tests\js\task-deliverables.test.cjs .\tests\js\groups.test.cjs
```

## Browser acceptance checks

Use disposable project/accounts with a leader, two assigned members and one unassigned member.

1. Create a task with description, multiple assignees, deadline and optional priority. Confirm it appears under the project and assignment notices use the configured email sender.
2. Expand/collapse with mouse, Enter and Space. Check the Tasks layout at narrow and desktop widths. Open several tasks and verify each form has independent errors.
3. Submit a valid link, then a small file. The same task reopens, work appears in its history and Contributions, and status remains unchanged.
4. Try neither/both file and link, an empty file, an oversized file and a non-HTTP(S) link. No new submission should be created. Link/notes should survive server validation.
5. Sign in as the unassigned member. No upload/status form is available for that task; a forged POST must not write anything. As a co-assignee, verify another member's private links/notes/files do not appear in your own history.
6. Send For review after all members are ready. Confirm further submissions are paused; an ordinary member cannot approve or mark Done. Leader Return for revision allows a new submission; leader Approve makes the task Done.
7. Use a past deadline on an unfinished task. Status and Overdue should both be visible; a later submission should be labeled Late. Test an unfinished task due within 48 hours for the reminder.
8. Verify Done tasks still expand, and completed/archived projects preserve history without write controls. Verify old project-level records remain in Contributions.

These manual checks exercise actual routing, model binding, anti-forgery middleware, Razor rendering and browser behavior beyond the service/controller tests. Record actual results before merging.

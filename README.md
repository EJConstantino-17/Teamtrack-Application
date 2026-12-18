# TeamTrack

TeamTrack is an ASP.NET Core MVC app for managing academic group projects.

## Local database setup

1. Install the .NET 10 SDK and SQL Server Express LocalDB, then open `TeamTrack.slnx` in Visual Studio.
2. Select **Tools → NuGet Package Manager → Package Manager Console**, choose **TeamTrack** as the default project, and run:

   ```powershell
   Update-Database -Context ApplicationDbContext
   ```

3. In SQL Server Object Explorer or SSMS, connect to `(localdb)\MSSQLLocalDB` with Windows Authentication and refresh **Databases**. The database is named **TeamTrack**.

Run the same migration command after pulling changes that include new migrations.

## Account setup (F1)

Registration uses an email address and a password of at least eight characters. To restrict registration to specific school domains, configure the exact domains as `Registration:AllowedSchoolEmailDomains:0`, `Registration:AllowedSchoolEmailDomains:1`, and so on. The default development setup accepts any valid email format.

In the Development environment, password reset messages are written to `obj/identity-email` as `.eml` files when SMTP is unconfigured. Open the message in an email client that renders .eml files, then click **Reset your password** while the app is running on the same address. A text editor shows the raw quoted-printable email, including line breaks and encoded equals signs that must be decoded before opening the link. Treat these files as sensitive and remove them after testing.

For inbox delivery, configure `IdentityEmail:Host`, `IdentityEmail:Port` (default 587, STARTTLS), `IdentityEmail:FromAddress`, and `IdentityEmail:PublicBaseUrl` (the app's HTTPS origin). If your SMTP server requires credentials, set `IdentityEmail:UserName` and `IdentityEmail:Password` through Visual Studio **Manage User Secrets** for local development or protected environment configuration for deployment.

## Groups and projects (F2)

From **My projects**, choose **Create project**. Create a new group with its first project, or select a group you already created. The creator becomes project leader. From the project page, the leader can invite by email or username, or leave the recipient blank to copy a one-time link. An invitee signs in, opens the link, and accepts the invitation. Each project supports up to 12 active members, including its leader.

F2 uses the same email configuration as password reset. Development email invitations are written to the same pickup folder when SMTP is unconfigured. To share a link across computers, use a TeamTrack URL the invitee can reach.

## Tasks and deadlines (F3)

Open a project and choose **Tasks and deadlines**. The project leader creates tasks, sets deadlines in Philippine time (UTC+08:00), and assigns one or more active members. Assigned members can update a task and submit it **For review**. The leader can approve it as **Done** or return it for revision. Unfinished tasks appear as **Overdue** after the deadline, and assignees see reminders for overdue tasks and deadlines within 48 hours.

New assignees receive an assignment email using the existing `IdentityEmail` settings. In Development without SMTP, messages go to `obj/identity-email`.

## Contributions and deliverables (F4)

Open a project and choose **Contributions**. Active members can submit either a file (up to 10 MB) or an HTTP/HTTPS link, with optional notes. Choose one of your assigned tasks to associate the submission with its deadline. Project-level submissions have no deadline. Members see their own records, and the leader can review the whole project's contributions, including records from former members.

Uploaded files are stored under `App_Data/deliverables`, outside `wwwroot` and ignored by Git. Back up this folder together with the SQL Server database. For deployed instances, use persistent storage for that folder so files remain available after a redeploy.

## Progress dashboard (F5)

Choose a project in **My projects** to open its dashboard. The dashboard shows overall completion, task status counts, the nearest deadlines, and recent project activity. Pending means unfinished and within deadline, while overdue tasks are counted separately. Use the project selector to switch workspaces or **View tasks** to see the full list.

## Peer evaluation (F6)

Open **Peer evaluation** from the project dashboard. Near the end of the project, the leader opens one evaluation. Each active member can submit ratings from 1 to 5 for every other teammate, with optional comments. The evaluation closes when everyone submits or the leader closes it. Completing or archiving the project also closes it. Joining and removing members are paused while an evaluation is open.

Results show per-criterion averages after the evaluation closes. Each member needs three ratings, or one from each teammate in a team of two or three. Members can also read comments addressed to them. Rater names are hidden, though small teams may infer who rated or commented.

## Activity history (F7)

Open **Activity history** from the project details or use **View all** in the dashboard's recent activity panel. The history shows who performed each recorded action and when, newest first. Filter by member, activity type, or an inclusive date range in Philippine time. Active project members can read the history, including records from former members and completed or archived projects.

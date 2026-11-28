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

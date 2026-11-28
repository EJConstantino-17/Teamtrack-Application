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

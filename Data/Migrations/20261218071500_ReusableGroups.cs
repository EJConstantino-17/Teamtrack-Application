using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeamTrack.Data.Migrations
{
    public partial class ReusableGroups : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NormalizedName", table: "ProjectGroups", type: "nvarchar(150)",
                maxLength: 150, nullable: false, defaultValue: "",
                collation: "Latin1_General_100_CI_AS_KS_WS");
            migrationBuilder.AddColumn<bool>(
                name: "HasLegacyNameConflict", table: "ProjectGroups", type: "bit", nullable: false, defaultValue: false);
            migrationBuilder.AddColumn<bool>(
                name: "RosterConfirmed", table: "ProjectGroups", type: "bit", nullable: false, defaultValue: false);
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArchivedAt", table: "ProjectGroups", type: "datetimeoffset", nullable: true);
            migrationBuilder.AddColumn<bool>(
                name: "IncludeGroupMembership", table: "ProjectInvitations", type: "bit", nullable: false, defaultValue: false);

            migrationBuilder.CreateTable(
                name: "GroupMembers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GroupId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(450)", nullable: false),
                    IsManager = table.Column<bool>(type: "bit", nullable: false),
                    JoinedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RemovedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GroupMembers", x => x.Id);
                    table.ForeignKey("FK_GroupMembers_AspNetUsers_UserId", x => x.UserId,
                        "AspNetUsers", "Id", onDelete: ReferentialAction.NoAction);
                    table.ForeignKey("FK_GroupMembers_ProjectGroups_GroupId", x => x.GroupId,
                        "ProjectGroups", "Id", onDelete: ReferentialAction.NoAction);
                });

            // Normalize the same Unicode whitespace characters as char.IsWhiteSpace.
            // Display names, IDs, projects and memberships are never merged or renamed.
            migrationBuilder.Sql("""
                UPDATE [ProjectGroups] SET [NormalizedName] = [Name];
                DECLARE @spaces nvarchar(25) =
                    NCHAR(9)+NCHAR(10)+NCHAR(11)+NCHAR(12)+NCHAR(13)+NCHAR(133)+NCHAR(160)+NCHAR(5760)
                    +NCHAR(8192)+NCHAR(8193)+NCHAR(8194)+NCHAR(8195)+NCHAR(8196)+NCHAR(8197)
                    +NCHAR(8198)+NCHAR(8199)+NCHAR(8200)+NCHAR(8201)+NCHAR(8202)
                    +NCHAR(8232)+NCHAR(8233)+NCHAR(8239)+NCHAR(8287)+NCHAR(12288);
                DECLARE @i int = 1;
                WHILE @i <= DATALENGTH(@spaces) / 2
                BEGIN
                    UPDATE [ProjectGroups] SET [NormalizedName] =
                        REPLACE([NormalizedName] COLLATE Latin1_General_100_BIN2, SUBSTRING(@spaces, @i, 1), N' ');
                    SET @i = @i + 1;
                END;
                WHILE EXISTS (SELECT 1 FROM [ProjectGroups] WHERE CHARINDEX(N'  ', [NormalizedName] COLLATE Latin1_General_100_BIN2) > 0)
                    UPDATE [ProjectGroups] SET [NormalizedName] = REPLACE([NormalizedName] COLLATE Latin1_General_100_BIN2, N'  ', N' ')
                    WHERE CHARINDEX(N'  ', [NormalizedName] COLLATE Latin1_General_100_BIN2) > 0;
                UPDATE [ProjectGroups] SET [NormalizedName] = LTRIM(RTRIM([NormalizedName]));

                ;WITH ranked AS
                (
                    SELECT [Id], ROW_NUMBER() OVER
                        (PARTITION BY [CreatedById], [NormalizedName] ORDER BY [Id]) AS position
                    FROM [ProjectGroups]
                )
                UPDATE g SET [HasLegacyNameConflict] = 1
                    FROM [ProjectGroups] g INNER JOIN ranked r ON r.[Id] = g.[Id]
                    WHERE r.position > 1;
                """);

            migrationBuilder.CreateIndex(
                name: "UX_ProjectGroups_Creator_NormalizedName", table: "ProjectGroups",
                columns: new[] { "CreatedById", "NormalizedName" }, unique: true,
                filter: "[HasLegacyNameConflict] = 0");
            migrationBuilder.CreateIndex(
                name: "IX_GroupMembers_GroupId_UserId", table: "GroupMembers",
                columns: new[] { "GroupId", "UserId" }, unique: true);
            migrationBuilder.CreateIndex(
                name: "IX_GroupMembers_UserId", table: "GroupMembers", column: "UserId");

            // These are roster candidates until a manager explicitly confirms them.
            // Do not infer access to any other existing project from group membership.
            migrationBuilder.Sql("""
                ;WITH candidates AS
                (
                    SELECT p.[ProjectGroupId] AS GroupId, pm.[UserId], pm.[JoinedAt],
                        CONVERT(int, pm.[IsLeader]) AS WasLeader,
                        CASE WHEN g.[CreatedById] = pm.[UserId] THEN 1 ELSE 0 END AS IsCreator
                    FROM [ProjectMembers] pm
                    INNER JOIN [Projects] p ON p.[Id] = pm.[ProjectId]
                    INNER JOIN [ProjectGroups] g ON g.[Id] = p.[ProjectGroupId]
                    INNER JOIN [AspNetUsers] u ON u.[Id] = pm.[UserId]
                    WHERE pm.[RemovedAt] IS NULL AND u.[NormalizedUserName] IS NOT NULL
                    UNION ALL
                    SELECT g.[Id], u.[Id], CONVERT(datetimeoffset, SYSUTCDATETIME()), 0, 1
                    FROM [ProjectGroups] g INNER JOIN [AspNetUsers] u ON u.[Id] = g.[CreatedById]
                    WHERE u.[NormalizedUserName] IS NOT NULL
                ), grouped AS
                (
                    SELECT GroupId, UserId, MIN(JoinedAt) AS JoinedAt,
                        MAX(WasLeader) AS WasLeader, MAX(IsCreator) AS IsCreator
                    FROM candidates GROUP BY GroupId, UserId
                ), ranked AS
                (
                    SELECT *, ROW_NUMBER() OVER
                        (PARTITION BY GroupId ORDER BY IsCreator DESC, WasLeader DESC, JoinedAt, UserId) AS position
                    FROM grouped
                )
                INSERT INTO [GroupMembers] ([GroupId], [UserId], [IsManager], [JoinedAt], [RemovedAt])
                    SELECT GroupId, UserId, CONVERT(bit, CASE WHEN position = 1 THEN 1 ELSE 0 END), JoinedAt, NULL
                    FROM ranked;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "GroupMembers");
            migrationBuilder.DropIndex(name: "UX_ProjectGroups_Creator_NormalizedName", table: "ProjectGroups");
            migrationBuilder.DropColumn(name: "IncludeGroupMembership", table: "ProjectInvitations");
            migrationBuilder.DropColumn(name: "ArchivedAt", table: "ProjectGroups");
            migrationBuilder.DropColumn(name: "HasLegacyNameConflict", table: "ProjectGroups");
            migrationBuilder.DropColumn(name: "RosterConfirmed", table: "ProjectGroups");
            migrationBuilder.DropColumn(name: "NormalizedName", table: "ProjectGroups");
        }
    }
}

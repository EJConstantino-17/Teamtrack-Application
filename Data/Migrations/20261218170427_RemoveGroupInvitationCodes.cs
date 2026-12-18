using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeamTrack.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemoveGroupInvitationCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_GroupInvitations_TokenHash",
                table: "GroupInvitations");

            migrationBuilder.DropColumn(
                name: "TokenHash",
                table: "GroupInvitations");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TokenHash",
                table: "GroupInvitations",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            // Old tokens cannot be recovered. Keep pending rows distinct on rollback.
            migrationBuilder.Sql("""
                UPDATE [GroupInvitations] SET [TokenHash] = CONVERT(varchar(64), CRYPT_GEN_RANDOM(32), 2);
                ALTER TABLE [GroupInvitations] ALTER COLUMN [TokenHash] nvarchar(64) NOT NULL;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_GroupInvitations_TokenHash",
                table: "GroupInvitations",
                column: "TokenHash",
                unique: true);
        }
    }
}

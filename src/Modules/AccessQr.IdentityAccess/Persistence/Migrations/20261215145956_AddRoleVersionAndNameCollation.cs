using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.IdentityAccess.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRoleVersionAndNameCollation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Name",
                schema: "identity_access",
                table: "BackofficeRoles",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: false,
                collation: "Latin1_General_100_CI_AS",
                oldClrType: typeof(string),
                oldType: "nvarchar(128)",
                oldMaxLength: 128);

            migrationBuilder.AddColumn<int>(
                name: "Version",
                schema: "identity_access",
                table: "BackofficeRoles",
                type: "int",
                nullable: false,
                defaultValue: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Version",
                schema: "identity_access",
                table: "BackofficeRoles");

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                schema: "identity_access",
                table: "BackofficeRoles",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(128)",
                oldMaxLength: 128,
                oldCollation: "Latin1_General_100_CI_AS");
        }
    }
}

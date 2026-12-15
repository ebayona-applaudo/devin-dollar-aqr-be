using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Audit.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLoginLockoutRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "IpAddress",
                schema: "audit",
                table: "LoginRecords",
                type: "nvarchar(45)",
                maxLength: 45,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(45)",
                oldMaxLength: 45);

            migrationBuilder.AddColumn<int>(
                name: "failed_attempts",
                schema: "audit",
                table: "LoginRecords",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "unlock_cause",
                schema: "audit",
                table: "LoginRecords",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "failed_attempts",
                schema: "audit",
                table: "LoginRecords");

            migrationBuilder.DropColumn(
                name: "unlock_cause",
                schema: "audit",
                table: "LoginRecords");

            migrationBuilder.AlterColumn<string>(
                name: "IpAddress",
                schema: "audit",
                table: "LoginRecords",
                type: "nvarchar(45)",
                maxLength: 45,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(45)",
                oldMaxLength: 45,
                oldNullable: true);
        }
    }
}

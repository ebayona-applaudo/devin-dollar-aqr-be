using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Audit.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLoginRecordUserAgentAndKeycloakEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "UserId",
                schema: "audit",
                table: "LoginRecords",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<string>(
                name: "KeycloakEventId",
                schema: "audit",
                table: "LoginRecords",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UserAgent",
                schema: "audit",
                table: "LoginRecords",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: false,
                defaultValue: "unknown");

            migrationBuilder.CreateTable(
                name: "KeycloakEventCursors",
                schema: "audit",
                columns: table => new
                {
                    ClientId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    LastEventTimeMs = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KeycloakEventCursors", x => x.ClientId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LoginRecords_KeycloakEventId",
                schema: "audit",
                table: "LoginRecords",
                column: "KeycloakEventId",
                unique: true,
                filter: "[KeycloakEventId] IS NOT NULL");

            migrationBuilder.Sql("""
                IF DATABASE_PRINCIPAL_ID(N'accessqr_app') IS NOT NULL
                    GRANT SELECT, INSERT, UPDATE ON [audit].[KeycloakEventCursors] TO [accessqr_app];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KeycloakEventCursors",
                schema: "audit");

            migrationBuilder.DropIndex(
                name: "IX_LoginRecords_KeycloakEventId",
                schema: "audit",
                table: "LoginRecords");

            migrationBuilder.DropColumn(
                name: "KeycloakEventId",
                schema: "audit",
                table: "LoginRecords");

            migrationBuilder.DropColumn(
                name: "UserAgent",
                schema: "audit",
                table: "LoginRecords");

            migrationBuilder.AlterColumn<Guid>(
                name: "UserId",
                schema: "audit",
                table: "LoginRecords",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);
        }
    }
}

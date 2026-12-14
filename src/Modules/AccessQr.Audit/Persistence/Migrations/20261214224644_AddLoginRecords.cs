using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Audit.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLoginRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LoginRecords",
                schema: "audit",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SessionId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    ClientId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    RolesJson = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    Platform = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    AuthenticationMethod = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Company = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    OccurredAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IpAddress = table.Column<string>(type: "nvarchar(45)", maxLength: 45, nullable: false),
                    Result = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LoginRecords", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LoginRecords_OccurredAtUtc",
                schema: "audit",
                table: "LoginRecords",
                column: "OccurredAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_LoginRecords_Platform_Result_OccurredAtUtc",
                schema: "audit",
                table: "LoginRecords",
                columns: new[] { "Platform", "Result", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_LoginRecords_SessionId_ClientId",
                schema: "audit",
                table: "LoginRecords",
                columns: new[] { "SessionId", "ClientId" },
                unique: true,
                filter: "[SessionId] IS NOT NULL");

            migrationBuilder.Sql("""
                IF DATABASE_PRINCIPAL_ID(N'accessqr_app') IS NULL
                    CREATE ROLE [accessqr_app];
                IF DATABASE_PRINCIPAL_ID(N'accessqr_audit_purge') IS NULL
                    CREATE ROLE [accessqr_audit_purge];
                GRANT SELECT, INSERT ON [audit].[LoginRecords] TO [accessqr_app];
                DENY UPDATE, DELETE ON [audit].[LoginRecords] TO [accessqr_app];
                GRANT SELECT, DELETE ON [audit].[LoginRecords] TO [accessqr_audit_purge];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LoginRecords",
                schema: "audit");
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.People.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBuildingAdministrators : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "people");

            migrationBuilder.CreateTable(
                name: "BuildingAdministrators",
                schema: "people",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BuildingId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Type = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    AssignmentState = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    InvitationStatus = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    InvitationSentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    InvitationExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    InvitationLinkHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BuildingAdministrators", x => x.Id);
                    table.CheckConstraint("CK_BuildingAdministrators_Assignment", "([AssignmentState] = 'ASSIGNED' AND [BuildingId] IS NOT NULL AND [Type] IS NOT NULL) OR ([AssignmentState] = 'PENDING_ASSIGNMENT' AND [BuildingId] IS NULL AND [Type] IS NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_BuildingAdministrators_BuildingId",
                schema: "people",
                table: "BuildingAdministrators",
                column: "BuildingId",
                unique: true,
                filter: "[Type] = 'PRINCIPAL'");

            migrationBuilder.CreateIndex(
                name: "IX_BuildingAdministrators_BuildingId_UserId",
                schema: "people",
                table: "BuildingAdministrators",
                columns: new[] { "BuildingId", "UserId" },
                unique: true,
                filter: "[BuildingId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_BuildingAdministrators_Code",
                schema: "people",
                table: "BuildingAdministrators",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BuildingAdministrators_PendingUser",
                schema: "people",
                table: "BuildingAdministrators",
                column: "UserId",
                unique: true,
                filter: "[BuildingId] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_BuildingAdministrators_UserId",
                schema: "people",
                table: "BuildingAdministrators",
                column: "UserId");

            migrationBuilder.AddForeignKey("FK_BuildingAdministrators_Users", "BuildingAdministrators", "UserId",
                "Users", schema: "people", principalSchema: "identity_access", principalColumn: "Id");
            migrationBuilder.AddForeignKey("FK_BuildingAdministrators_Buildings", "BuildingAdministrators", "BuildingId",
                "Buildings", schema: "people", principalSchema: "catalogs", principalColumn: "Id");
            migrationBuilder.Sql("""
                EXEC(N'CREATE VIEW [people].[BuildingAdministratorDirectory]
                    AS SELECT a.BuildingId, a.UserId, u.GivenName AS FirstName, u.Surname AS LastName, u.Email, a.Type
                    FROM [people].[BuildingAdministrators] a
                    INNER JOIN [identity_access].[Users] u ON u.Id = a.UserId
                    WHERE a.BuildingId IS NOT NULL AND a.Type IS NOT NULL');
                IF EXISTS (SELECT 1 FROM sys.sequences WHERE schema_id = SCHEMA_ID(N'identifiers')
                    AND name = N'BuildingAdministrator' AND CONVERT(bigint, current_value) < 4)
                    ALTER SEQUENCE [identifiers].[BuildingAdministrator] RESTART WITH 4;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP VIEW [people].[BuildingAdministratorDirectory]");
            migrationBuilder.DropTable(
                name: "BuildingAdministrators",
                schema: "people");
        }
    }
}

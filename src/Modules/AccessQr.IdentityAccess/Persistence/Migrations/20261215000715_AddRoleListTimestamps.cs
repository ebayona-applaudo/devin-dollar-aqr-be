using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.IdentityAccess.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRoleListTimestamps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArchivedAt",
                schema: "identity_access",
                table: "BackofficeRoles",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                schema: "identity_access",
                table: "BackofficeRoles",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UpdatedAt",
                schema: "identity_access",
                table: "BackofficeRoles",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.Sql("""
                IF OBJECT_ID(N'audit.Records', N'U') IS NOT NULL
                    EXEC(N'
                        UPDATE role
                        SET [CreatedAt] = seed.[OccurredAtUtc], [UpdatedAt] = seed.[OccurredAtUtc]
                        FROM [identity_access].[BackofficeRoles] AS role
                        INNER JOIN (
                            SELECT [EntityId], MIN([OccurredAtUtc]) AS [OccurredAtUtc]
                            FROM [audit].[Records]
                            WHERE [EntityType] = N''BackofficeRole'' AND [Action] = N''seed''
                                AND [Actor] = N''system'' AND [CorrelationId] = N''identity-seed''
                            GROUP BY [EntityId]
                        ) AS seed ON seed.[EntityId] = LOWER(CONVERT(nvarchar(36), role.[Id]));
                    ');

                EXEC(N'
                    DECLARE @backfill datetimeoffset = SYSUTCDATETIME();
                    UPDATE [identity_access].[BackofficeRoles]
                    SET [CreatedAt] = @backfill, [UpdatedAt] = @backfill
                    WHERE [CreatedAt] IS NULL;
                ');
                """);

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "CreatedAt",
                schema: "identity_access",
                table: "BackofficeRoles",
                type: "datetimeoffset",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "datetimeoffset",
                oldNullable: true);

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "UpdatedAt",
                schema: "identity_access",
                table: "BackofficeRoles",
                type: "datetimeoffset",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "datetimeoffset",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ArchivedAt",
                schema: "identity_access",
                table: "BackofficeRoles");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                schema: "identity_access",
                table: "BackofficeRoles");

            migrationBuilder.DropColumn(
                name: "UpdatedAt",
                schema: "identity_access",
                table: "BackofficeRoles");
        }
    }
}

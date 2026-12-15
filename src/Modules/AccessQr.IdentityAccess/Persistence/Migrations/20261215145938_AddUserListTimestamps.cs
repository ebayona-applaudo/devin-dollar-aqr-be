using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.IdentityAccess.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserListTimestamps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArchivedAt",
                schema: "identity_access",
                table: "Users",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                schema: "identity_access",
                table: "Users",
                type: "datetimeoffset",
                nullable: false,
                defaultValueSql: "SYSUTCDATETIME()");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UpdatedAt",
                schema: "identity_access",
                table: "Users",
                type: "datetimeoffset",
                nullable: false,
                defaultValueSql: "SYSUTCDATETIME()");

            migrationBuilder.Sql("""
                IF OBJECT_ID(N'audit.Records', N'U') IS NOT NULL
                    EXEC(N'
                        UPDATE account
                        SET [CreatedAt] = history.[OccurredAtUtc], [UpdatedAt] = history.[OccurredAtUtc]
                        FROM [identity_access].[Users] AS account
                        INNER JOIN (
                            SELECT [EntityId], MIN([OccurredAtUtc]) AS [OccurredAtUtc]
                            FROM [audit].[Records]
                            WHERE [EntityType] = N''User'' AND [Action] IN (N''seed'', N''provision'')
                            GROUP BY [EntityId]
                        ) AS history ON history.[EntityId] = LOWER(CONVERT(nvarchar(36), account.[Id]));
                    ');

                EXEC(N'
                    UPDATE [identity_access].[Users] SET [ArchivedAt] = [UpdatedAt]
                    WHERE [Status] = N''Archived'';
                ');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ArchivedAt",
                schema: "identity_access",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                schema: "identity_access",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "UpdatedAt",
                schema: "identity_access",
                table: "Users");
        }
    }
}

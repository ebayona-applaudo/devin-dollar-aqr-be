using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Catalogs.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduledProfileSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ScheduledFor",
                schema: "catalogs",
                table: "HikCentralProfileSyncRuns",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_HikCentralProfileSyncRuns_ScheduledFor",
                schema: "catalogs",
                table: "HikCentralProfileSyncRuns",
                column: "ScheduledFor",
                unique: true,
                filter: "[ScheduledFor] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_HikCentralProfileSyncRuns_ScheduledFor",
                schema: "catalogs",
                table: "HikCentralProfileSyncRuns");

            migrationBuilder.DropColumn(
                name: "ScheduledFor",
                schema: "catalogs",
                table: "HikCentralProfileSyncRuns");
        }
    }
}

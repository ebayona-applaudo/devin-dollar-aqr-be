using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Catalogs.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddHikCentralProfileCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HikCentralExemptProfileNames",
                schema: "catalogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false, collation: "Latin1_General_100_CI_AS")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HikCentralExemptProfileNames", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HikCentralProfiles",
                schema: "catalogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    HikCentralId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    SchedulesText = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    MetadataJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ElementCount = table.Column<int>(type: "int", nullable: false),
                    SyncState = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedBySync = table.Column<bool>(type: "bit", nullable: false),
                    LastSyncedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HikCentralProfiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HikCentralProfileSyncRuns",
                schema: "catalogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Origin = table.Column<string>(type: "nvarchar(9)", maxLength: 9, nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ActorEmail = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    OriginIp = table.Column<string>(type: "nvarchar(45)", maxLength: 45, nullable: true),
                    OffsetHours = table.Column<int>(type: "int", nullable: false),
                    Result = table.Column<string>(type: "nvarchar(7)", maxLength: 7, nullable: false),
                    NewCount = table.Column<int>(type: "int", nullable: false),
                    UpdatedCount = table.Column<int>(type: "int", nullable: false),
                    UnchangedCount = table.Column<int>(type: "int", nullable: false),
                    DeletedCount = table.Column<int>(type: "int", nullable: false),
                    ErrorCode = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    ErrorMessage = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HikCentralProfileSyncRuns", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HikCentralExemptProfileNames_Name",
                schema: "catalogs",
                table: "HikCentralExemptProfileNames",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HikCentralProfiles_HikCentralId",
                schema: "catalogs",
                table: "HikCentralProfiles",
                column: "HikCentralId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HikCentralProfiles_SyncState_Name",
                schema: "catalogs",
                table: "HikCentralProfiles",
                columns: new[] { "SyncState", "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_HikCentralProfileSyncRuns_Result_EndedAt",
                schema: "catalogs",
                table: "HikCentralProfileSyncRuns",
                columns: new[] { "Result", "EndedAt" });

            migrationBuilder.InsertData(
                schema: "catalogs",
                table: "HikCentralExemptProfileNames",
                columns: new[] { "Id", "Name" },
                values: new object[,]
                {
                    { new Guid("019b2018-1000-7000-8000-000000000006"), "Pluma" },
                    { new Guid("019b2018-1000-7000-8000-000000000007"), "Molinete" }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HikCentralExemptProfileNames",
                schema: "catalogs");

            migrationBuilder.DropTable(
                name: "HikCentralProfiles",
                schema: "catalogs");

            migrationBuilder.DropTable(
                name: "HikCentralProfileSyncRuns",
                schema: "catalogs");
        }
    }
}

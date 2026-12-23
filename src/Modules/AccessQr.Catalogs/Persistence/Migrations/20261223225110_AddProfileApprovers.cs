using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Catalogs.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProfileApprovers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ApproversUpdatedAt",
                schema: "catalogs",
                table: "HikCentralProfiles",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProfileApprovers",
                schema: "catalogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Role = table.Column<string>(type: "nvarchar(6)", maxLength: 6, nullable: false),
                    AssignedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProfileApprovers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProfileApprovers_HikCentralProfiles_ProfileId",
                        column: x => x.ProfileId,
                        principalSchema: "catalogs",
                        principalTable: "HikCentralProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProfileApprovers_ProfileId_Role",
                schema: "catalogs",
                table: "ProfileApprovers",
                columns: new[] { "ProfileId", "Role" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProfileApprovers_UserId",
                schema: "catalogs",
                table: "ProfileApprovers",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProfileApprovers",
                schema: "catalogs");

            migrationBuilder.DropColumn(
                name: "ApproversUpdatedAt",
                schema: "catalogs",
                table: "HikCentralProfiles");
        }
    }
}

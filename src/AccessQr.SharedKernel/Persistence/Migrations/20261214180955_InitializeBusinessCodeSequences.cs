using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.SharedKernel.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitializeBusinessCodeSequences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "identifiers");

            migrationBuilder.CreateSequence(
                name: "BackofficeUser",
                schema: "identifiers",
                startValue: 1001L);

            migrationBuilder.CreateSequence(
                name: "Building",
                schema: "identifiers");

            migrationBuilder.CreateSequence(
                name: "BuildingAdministrator",
                schema: "identifiers");

            migrationBuilder.CreateSequence(
                name: "DollarcityHost",
                schema: "identifiers");

            migrationBuilder.CreateSequence(
                name: "ExternalHost",
                schema: "identifiers");

            migrationBuilder.CreateSequence(
                name: "Request",
                schema: "identifiers");

            migrationBuilder.CreateSequence(
                name: "Tenant",
                schema: "identifiers");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropSequence(
                name: "BackofficeUser",
                schema: "identifiers");

            migrationBuilder.DropSequence(
                name: "Building",
                schema: "identifiers");

            migrationBuilder.DropSequence(
                name: "BuildingAdministrator",
                schema: "identifiers");

            migrationBuilder.DropSequence(
                name: "DollarcityHost",
                schema: "identifiers");

            migrationBuilder.DropSequence(
                name: "ExternalHost",
                schema: "identifiers");

            migrationBuilder.DropSequence(
                name: "Request",
                schema: "identifiers");

            migrationBuilder.DropSequence(
                name: "Tenant",
                schema: "identifiers");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Visits.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitializeVisits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema("visits");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}

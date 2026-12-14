using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.People.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitializePeople : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema("people");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}

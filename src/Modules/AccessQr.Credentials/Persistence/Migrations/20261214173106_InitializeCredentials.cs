using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Credentials.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitializeCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema("credentials");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}

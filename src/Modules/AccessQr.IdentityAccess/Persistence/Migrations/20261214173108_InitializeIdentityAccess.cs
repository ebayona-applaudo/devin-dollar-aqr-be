using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.IdentityAccess.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitializeIdentityAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema("identity_access");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}

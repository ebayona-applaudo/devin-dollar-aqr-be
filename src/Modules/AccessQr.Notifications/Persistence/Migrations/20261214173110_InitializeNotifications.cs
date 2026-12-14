using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Notifications.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitializeNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema("notifications");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}

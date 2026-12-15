using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Catalogs.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMaxVisitorsPerRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxVisitorsPerRequest",
                schema: "catalogs",
                table: "VisitFormConfigurations",
                type: "int",
                nullable: false,
                defaultValue: 10);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaxVisitorsPerRequest",
                schema: "catalogs",
                table: "VisitFormConfigurations");
        }
    }
}

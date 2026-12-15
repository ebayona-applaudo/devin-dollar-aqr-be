using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Catalogs.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRejectionReasons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RejectionReasons",
                schema: "catalogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Active = table.Column<bool>(type: "bit", nullable: false),
                    Order = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RejectionReasons", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RejectionReasons_Code",
                schema: "catalogs",
                table: "RejectionReasons",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RejectionReasons_Order",
                schema: "catalogs",
                table: "RejectionReasons",
                column: "Order",
                unique: true);

            migrationBuilder.InsertData(
                schema: "catalogs",
                table: "RejectionReasons",
                columns: ["Id", "Code", "Name", "Active", "Order"],
                values: new object[,]
                {
                    { new Guid("01a2776b-a8d0-7dd6-a836-52194aa30101"), "UNSCHEDULED_VISIT", "Visita no agendada", true, 1 },
                    { new Guid("01a2776b-a8d0-7dd6-a836-52194aa30102"), "INCOMPLETE_DOCUMENTATION", "Documentación incompleta", true, 2 },
                    { new Guid("01a2776b-a8d0-7dd6-a836-52194aa30103"), "BLACKLISTED_PERSON", "Persona en lista negra", true, 3 },
                    { new Guid("01a2776b-a8d0-7dd6-a836-52194aa30104"), "OUTSIDE_AUTHORIZED_HOURS", "Fuera de horario autorizado", true, 4 },
                    { new Guid("01a2776b-a8d0-7dd6-a836-52194aa30105"), "NO_HOST_AUTHORIZATION", "Sin autorización del anfitrión", true, 5 }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RejectionReasons",
                schema: "catalogs");
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Catalogs.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddVisitFormConfiguration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "catalogs");

            migrationBuilder.CreateTable(
                name: "VisitFormConfigurations",
                schema: "catalogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VisitFormConfigurations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "VisitFormFields",
                schema: "catalogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConfigurationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Section = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Key = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Predefined = table.Column<bool>(type: "bit", nullable: false),
                    Locked = table.Column<bool>(type: "bit", nullable: false),
                    Enabled = table.Column<bool>(type: "bit", nullable: false),
                    Required = table.Column<bool>(type: "bit", nullable: false),
                    Type = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    Order = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VisitFormFields", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VisitFormFields_VisitFormConfigurations_ConfigurationId",
                        column: x => x.ConfigurationId,
                        principalSchema: "catalogs",
                        principalTable: "VisitFormConfigurations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VisitFormFields_ConfigurationId_Key",
                schema: "catalogs",
                table: "VisitFormFields",
                columns: new[] { "ConfigurationId", "Key" },
                unique: true);

            var configurationId = new Guid("01a2776b-a8d0-7dd6-a836-52194aa30000");
            migrationBuilder.InsertData(
                schema: "catalogs",
                table: "VisitFormConfigurations",
                columns: ["Id", "Version", "UpdatedAt"],
                values: [configurationId, 1, new DateTimeOffset(2026, 12, 15, 1, 57, 54, TimeSpan.Zero)]);

            InsertFields("BASIC", 1,
                ("firstName", "Nombres", true),
                ("lastName", "Apellidos", true),
                ("documentType", "Tipo de documento", false),
                ("documentNumber", "Número de documento", false),
                ("mobilePhone", "Celular", false),
                ("email", "Correo electrónico", false),
                ("company", "Empresa / Entidad", false),
                ("comment", "Comentario / Nota", false));
            InsertFields("VISIT_DETAILS", 9,
                ("host", "Anfitrión", true),
                ("visitReason", "Motivo de visita", true),
                ("validity", "Vigencia", true),
                ("usageCount", "Cantidad de usos", false),
                ("parkingRequired", "Parqueo requerido", false),
                ("specialAccessRequired", "Acceso especial requerido", false),
                ("attachments", "Archivos adjuntos", false));

            void InsertFields(string section, int firstId, params (string Key, string Name, bool Locked)[] fields)
            {
                for (var index = 0; index < fields.Length; index++)
                {
                    var (key, name, locked) = fields[index];
                    migrationBuilder.InsertData(
                        schema: "catalogs",
                        table: "VisitFormFields",
                        columns: ["Id", "ConfigurationId", "Section", "Key", "Name", "Predefined", "Locked", "Enabled",
                            "Required", "Order"],
                        values: [new Guid($"01a2776b-a8d0-7dd6-a836-52194aa3{firstId + index:x4}"), configurationId,
                            section, key, name, true, locked, true, locked, index + 1]);
                }
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VisitFormFields",
                schema: "catalogs");

            migrationBuilder.DropTable(
                name: "VisitFormConfigurations",
                schema: "catalogs");
        }
    }
}

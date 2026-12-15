using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Catalogs.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddVisitFormCustomFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_VisitFormFields_ConfigurationId_Key",
                schema: "catalogs",
                table: "VisitFormFields");

            migrationBuilder.AlterColumn<string>(
                name: "Key",
                schema: "catalogs",
                table: "VisitFormFields",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                schema: "catalogs",
                table: "VisitFormFields",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                schema: "catalogs",
                table: "VisitFormFields",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_VisitFormFields_ConfigurationId_Key",
                schema: "catalogs",
                table: "VisitFormFields",
                columns: new[] { "ConfigurationId", "Key" },
                unique: true,
                filter: "[Key] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM [catalogs].[VisitFormFields] WHERE [Predefined] = 0");

            migrationBuilder.DropIndex(
                name: "IX_VisitFormFields_ConfigurationId_Key",
                schema: "catalogs",
                table: "VisitFormFields");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                schema: "catalogs",
                table: "VisitFormFields");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                schema: "catalogs",
                table: "VisitFormFields");

            migrationBuilder.AlterColumn<string>(
                name: "Key",
                schema: "catalogs",
                table: "VisitFormFields",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_VisitFormFields_ConfigurationId_Key",
                schema: "catalogs",
                table: "VisitFormFields",
                columns: new[] { "ConfigurationId", "Key" },
                unique: true);
        }
    }
}

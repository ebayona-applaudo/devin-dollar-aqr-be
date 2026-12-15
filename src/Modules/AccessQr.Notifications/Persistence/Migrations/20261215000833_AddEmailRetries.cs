using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Notifications.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddEmailRetries : Migration
    {
        private static readonly Guid DeliveryTemplateId = new("019b1f84-9d00-7000-8000-000000000001");
        private static readonly Guid DegradationTemplateId = new("019b1f84-9d00-7000-8000-000000000002");
        private static readonly DateTimeOffset PublishedAt = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AttemptCount",
                schema: "notifications",
                table: "Notifications",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextRetryAt",
                schema: "notifications",
                table: "Notifications",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EmailOutages",
                schema: "notifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    AlertedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailOutages", x => x.Id);
                });

            AddTemplate(migrationBuilder, DeliveryTemplateId, "DeliveryPermanentlyFailed",
                "No se pudo entregar una notificación de AccessQR",
                "Se agotaron los intentos de envío de la notificación {{notificationId}}.");
            AddTemplate(migrationBuilder, DegradationTemplateId, "EmailServiceDegraded",
                "Interrupción del servicio de correo de AccessQR",
                "El servicio de correo presentó una interrupción prolongada. Los envíos pendientes se reintentan según la programación.");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData("Templates", "Id", DeliveryTemplateId, schema: "notifications");
            migrationBuilder.DeleteData("Templates", "Id", DegradationTemplateId, schema: "notifications");

            migrationBuilder.DropTable(
                name: "EmailOutages",
                schema: "notifications");

            migrationBuilder.DropColumn(
                name: "AttemptCount",
                schema: "notifications",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "NextRetryAt",
                schema: "notifications",
                table: "Notifications");
        }

        private static void AddTemplate(MigrationBuilder migrationBuilder, Guid id, string type, string subject, string body)
        {
            var html = $$$"""
                <!doctype html>
                <html lang="es">
                <body style="margin:0;background:#f4f5f7;font-family:Arial,sans-serif;color:#1c2430">
                  <div style="max-width:600px;margin:auto;padding:24px;background:#fff">
                    <h1>AccessQR</h1>
                    <p>{{{body}}}</p>
                    <p><a href="{{baseUrl}}">Abrir AccessQR</a></p>
                    <p>Equipo AccessQR</p>
                  </div>
                </body>
                </html>
                """;
            migrationBuilder.InsertData("Templates",
                new[] { "Id", "Type", "Version", "Subject", "HtmlBody", "CreatedAt", "Author" },
                new object[] { id, type, 1, subject, html, PublishedAt, "Equipo AccessQR" }, schema: "notifications");
        }
    }
}

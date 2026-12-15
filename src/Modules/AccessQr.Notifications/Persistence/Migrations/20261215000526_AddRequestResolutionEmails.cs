using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Notifications.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRequestResolutionEmails : Migration
    {
        private static readonly Guid ApprovedTemplateId = new("01a27704-c8dc-76fd-8869-f452288831ee");
        private static readonly Guid RejectedTemplateId = new("01a27704-c8dc-7bae-aeeb-cae75d41f52b");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "RequesterUserId",
                schema: "notifications",
                table: "Notifications",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ResolvedRequestId",
                schema: "notifications",
                table: "Notifications",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_ResolvedRequestId",
                schema: "notifications",
                table: "Notifications",
                column: "ResolvedRequestId",
                unique: true,
                filter: "[ResolvedRequestId] IS NOT NULL");

            InsertTemplate(migrationBuilder, ApprovedTemplateId, "REQUEST_APPROVED",
                "Solicitud {{requestNumber}} {{approval}}",
                """
                {{#if partiallyApproved}}<p>Tu solicitud de visita {{requestNumber}} fue aprobada parcialmente: se aprobaron los niveles de acceso que se indican abajo.</p>{{/if}}
                {{#if fullyApproved}}<p>Tu solicitud de visita {{requestNumber}} fue aprobada.</p>{{/if}}
                <p><strong>Visitantes:</strong></p>
                <ul>{{#each visitors}}<li>{{this}}</li>{{/each}}</ul>
                <p><strong>Vigencia:</strong> desde {{startsAt}} hasta {{endsAt}}</p>
                <p><strong>Niveles de acceso aprobados:</strong></p>
                <ul>{{#each approvedLevels}}<li>{{profile}}{{#if areas}}: {{areas}}{{/if}}</li>{{/each}}</ul>
                <p><strong>Próximos pasos:</strong></p>
                <p>El código QR de cada visitante se generará automáticamente antes del inicio de la visita. Cuando esté disponible, envíaselo a tu visitante desde "Mis solicitudes" → "Ver QR" → "Enviar".</p>
                """, "{{baseUrl}}/solicitudes", "Ir a Mis solicitudes");

            InsertTemplate(migrationBuilder, RejectedTemplateId, "REQUEST_REJECTED",
                "Solicitud {{requestNumber}} rechazada",
                """
                <p>Tu solicitud de visita {{requestNumber}} fue rechazada.</p>
                <p><strong>Visitantes:</strong></p>
                <ul>{{#each visitors}}<li>{{this}}</li>{{/each}}</ul>
                <p><strong>Motivos de rechazo:</strong></p>
                <ul>{{#each rejectedLevels}}<li>{{profile}}: {{reasons}}{{#if comment}}<br>Comentario del aprobador: {{comment}}{{/if}}</li>{{/each}}</ul>
                <p>Si necesitas que la visita se realice, puedes crear una nueva solicitud desde "Nueva Visita" en AccessQR.</p>
                """, "{{baseUrl}}/", "Ir a AccessQR");
        }

        private static void InsertTemplate(MigrationBuilder migrationBuilder, Guid id, string type, string subject,
            string content, string link, string button)
        {
            var html = $$"""
                <!doctype html>
                <html lang="es">
                <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
                <body style="margin:0;padding:24px 12px;background:#f0f0f0;color:#000;font-family:Roboto,Arial,sans-serif">
                  <div style="max-width:600px;margin:0 auto;background:#fff">
                    <div style="padding:16px 24px;background:#008755;color:#fff;font-size:22px;font-weight:bold">AccessQR</div>
                    <div style="padding:24px;line-height:1.5">
                      <p>Hola {{"{{firstName}}"}}:</p>
                      {{content}}
                      <p><a href="{{link}}" style="display:inline-block;padding:10px 16px;background:#008755;color:#fff;text-decoration:none">{{button}}</a></p>
                      <p style="overflow-wrap:anywhere">{{link}}</p>
                      <p>Gracias,<br>Equipo AccessQR</p>
                    </div>
                  </div>
                  <p style="max-width:600px;margin:16px auto;text-align:center;font-size:12px">Este es un correo automático de AccessQR. Por favor, no respondas a este mensaje.</p>
                </body>
                </html>
                """;
            migrationBuilder.InsertData(
                schema: "notifications",
                table: "Templates",
                columns: ["Id", "Type", "Version", "Subject", "HtmlBody", "CreatedAt", "Author"],
                values: [id, type, 1, subject, html, new DateTimeOffset(2026, 12, 15, 0, 5, 26, TimeSpan.Zero), "Equipo AccessQR"]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData("Templates", "Id", ApprovedTemplateId, schema: "notifications");
            migrationBuilder.DeleteData("Templates", "Id", RejectedTemplateId, schema: "notifications");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_ResolvedRequestId",
                schema: "notifications",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "RequesterUserId",
                schema: "notifications",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "ResolvedRequestId",
                schema: "notifications",
                table: "Notifications");
        }
    }
}

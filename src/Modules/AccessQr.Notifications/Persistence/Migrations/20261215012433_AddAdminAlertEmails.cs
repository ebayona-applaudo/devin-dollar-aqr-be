using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Notifications.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAdminAlertEmails : Migration
    {
        private static readonly Guid BuildingDisabledId = new("01a2774d-4f1e-75cc-b973-8525e02cffc6");
        private static readonly Guid PrincipalMissingId = new("01a2774d-4f1e-7046-a724-7960aefdae96");
        private static readonly Guid ApproverDisabledId = new("01a2774d-4f1e-7e19-93fe-7616bebc0c60");
        private static readonly Guid DirectoryAbortedId = new("01a2774d-4f1e-7f95-a099-ae54862f49d8");
        private static readonly Guid QrFailedId = new("01a2774d-4f1e-743d-9304-620e2e3a4492");
        private static readonly Guid ProfileSyncId = new("01a2774d-4f1e-7dc8-b8d2-950c16b9c761");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DirectoryPersonId",
                schema: "notifications",
                table: "Notifications",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AdminAlertClaims",
                schema: "notifications",
                columns: table => new
                {
                    Key = table.Column<string>(type: "nvarchar(160)", maxLength: 160, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdminAlertClaims", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_DirectoryPersonId_Status",
                schema: "notifications",
                table: "Notifications",
                columns: new[] { "DirectoryPersonId", "Status" });

            InsertTemplate(migrationBuilder, BuildingDisabledId, "BUILDING_ADMIN_DISABLED_AD",
                "Alerta: Administrador de edificio dado de baja",
                """
                <p>La cuenta de {{name}} ({{email}}) fue deshabilitada en el directorio corporativo de Dollarcity y se retiró como administrador de los siguientes edificios:</p>
                <ul>{{#each buildings}}<li>{{code}} – {{name}}: {{role}}{{#if principalMissing}} (sin Administrador Principal){{/if}}</li>{{/each}}</ul>
                <p>Fecha de detección: {{detectedAt}}</p>
                <p>Acción requerida: Asigna un nuevo Administrador desde Catálogos.</p>
                """);
            InsertTemplate(migrationBuilder, PrincipalMissingId, "BUILDING_ADMIN_PRINCIPAL_MISSING",
                "Alerta: Edificio sin Administrador Principal – {{buildingCode}}",
                """
                <p>El edificio {{buildingCode}} – {{buildingName}} quedó sin Administrador Principal porque la cuenta de {{name}} ({{email}}) fue deshabilitada en el directorio corporativo.</p>
                <p>Fecha de detección: {{detectedAt}}</p>
                <p>Acción requerida: asignar un reemplazo desde Catálogos.</p>
                """);
            InsertTemplate(migrationBuilder, ApproverDisabledId, "APPROVER_DISABLED_AD",
                "Alerta: Aprobador de perfil HikCentral dado de baja",
                """
                <h1>Aprobador no disponible</h1>
                <p>La cuenta de {{name}} ({{email}}) fue deshabilitada en el directorio corporativo de Dollarcity y se retiró como aprobador de los siguientes perfiles de HikCentral:</p>
                <ul>{{#each profiles}}<li>{{name}}: {{role}} (rol vacante)</li>{{/each}}</ul>
                <p>Fecha de detección: {{detectedAt}}</p>
                <p>Acción requerida: Asigna un nuevo aprobador desde Catálogos.</p>
                """);
            InsertTemplate(migrationBuilder, DirectoryAbortedId, "DIRECTORY_RUN_ABORTED",
                "Alerta: Revisión del directorio corporativo cancelada",
                """
                <p>La revisión automática del directorio corporativo del {{runAt}} se canceló sin retirar a nadie, porque habría retirado a {{wouldRemove}} de {{tracked}} personas monitoreadas (más del 20 % y más de 10 personas).</p>
                <p>Acción requerida: verifica el estado de las cuentas en el directorio corporativo. La siguiente revisión se ejecutará a la hora programada.</p>
                """);
            InsertTemplate(migrationBuilder, QrFailedId, "QR_GENERATION_FAILED",
                "Error al generar QR – Solicitud {{requestNumber}}",
                """
                <p>No fue posible generar el código QR de acceso para {{count}} visitante de la solicitud {{requestNumber}} (anfitrión {{host}}, visita {{visit}}).</p>
                {{#each visitors}}
                <p>Visitante afectado: {{name}}<br>{{#if reason}}Motivo del error: {{reason}}<br>{{/if}}Fecha del error: {{failedAt}}</p>
                {{/each}}
                <p>Este visitante no recibirá su QR hasta que se resuelva. Te pedimos que revises la disponibilidad de HikCentral y coordines con el anfitrión. Mientras tanto, verá "QR no disponible" en Mis solicitudes.</p>
                """, "Ir a la consola");
            InsertTemplate(migrationBuilder, ProfileSyncId, "HIKCENTRAL_PROFILE_SYNC_RESULT",
                "Resultado de sincronización de perfiles HikCentral — {{runAt}}",
                """
                {{#if succeeded}}<p>La sincronización de perfiles HikCentral del {{runAt}} finalizó correctamente.</p>{{/if}}
                {{#if failed}}<p>La sincronización de perfiles HikCentral del {{runAt}} no se completó. El catálogo de perfiles no se modificó.</p>{{/if}}
                <p>Origen: {{origin}}</p>
                {{#if succeeded}}
                <p>Perfiles nuevos: {{new}}<br>Perfiles actualizados: {{updated}}<br>Perfiles sin cambios: {{unchanged}}<br>Perfiles eliminados: {{deleted}}</p>
                {{/if}}
                {{#if failed}}<p>Error: {{errorCode}} – {{errorMessage}}</p>{{/if}}
                """);
        }

        private static void InsertTemplate(MigrationBuilder migrationBuilder, Guid id, string type, string subject,
            string content, string button = "Ir al Backoffice")
        {
            const string link = "{{baseUrl}}/";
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
                values: [id, type, 1, subject, html, new DateTimeOffset(2026, 12, 15, 1, 24, 33, TimeSpan.Zero), "Equipo AccessQR"]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var id in new[] { BuildingDisabledId, PrincipalMissingId, ApproverDisabledId, DirectoryAbortedId,
                     QrFailedId, ProfileSyncId })
                migrationBuilder.DeleteData("Templates", "Id", id, schema: "notifications");

            migrationBuilder.DropTable(
                name: "AdminAlertClaims",
                schema: "notifications");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_DirectoryPersonId_Status",
                schema: "notifications",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "DirectoryPersonId",
                schema: "notifications",
                table: "Notifications");
        }
    }
}

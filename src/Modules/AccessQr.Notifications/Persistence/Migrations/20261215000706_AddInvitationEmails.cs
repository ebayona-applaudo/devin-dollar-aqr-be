using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Notifications.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddInvitationEmails : Migration
    {
        private static readonly Guid BuildingId = new("019b090c-0000-7000-8000-000000000001");
        private static readonly Guid TenantId = new("019b090c-0000-7000-8000-000000000002");
        private static readonly Guid HostId = new("019b090c-0000-7000-8000-000000000003");
        private static readonly DateTimeOffset CreatedAt = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                schema: "notifications",
                table: "Notifications",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_IdempotencyKey",
                schema: "notifications",
                table: "Notifications",
                column: "IdempotencyKey",
                unique: true,
                filter: "[IdempotencyKey] IS NOT NULL");

            RenameInvitationTypes(migrationBuilder, reverse: false);

            migrationBuilder.InsertData(
                schema: "notifications",
                table: "Templates",
                columns: new[] { "Id", "Type", "Version", "Subject", "HtmlBody", "CreatedAt", "Author" },
                values: new object[,]
                {
                    { BuildingId, "BUILDING_ADMIN_INVITATION", 1, "Invitación a AccessQR – Administrador de edificio",
                        Layout("""
                            <p>Fuiste registrado como administrador de edificio en AccessQR, la plataforma de visitas de Dollarcity.</p>
                            {{#if hasBuildings}}
                            <p>Edificios asignados:</p>
                            <ul>
                            {{#each buildings}}
                              <li>{{Code}} – {{Name}} ({{Type}})</li>
                            {{/each}}
                            </ul>
                            {{/if}}
                            {{#if noBuildings}}<p>Aún no tienes edificios asignados.</p>{{/if}}
                            <p>Tu usuario: {{recipientEmail}}</p>
                            <p>Ingresa con tu cuenta corporativa de Dollarcity usando el botón "Ingresar como Empleado Dollarcity". No necesitas crear una contraseña.</p>
                            """, "Ingresar a AccessQR", "<p>Este enlace vence el {{expiresAt}}.</p>"), CreatedAt, "Equipo AccessQR" },
                    { TenantId, "TENANT_ADMIN_INVITATION", 1, "Activa tu cuenta en AccessQR",
                        Layout("""
                            <p>Fuiste registrado como administrador de inquilinos de {{companyName}} ({{tenantCode}}), edificio {{buildingName}}, en AccessQR.</p>
                            <p>Tu usuario: {{recipientEmail}}</p>
                            <p>Para activar tu cuenta, crea tu contraseña con el siguiente enlace:</p>
                            """, "Activar mi cuenta", ActivationClosing), CreatedAt, "Equipo AccessQR" },
                    { HostId, "EXTERNAL_HOST_INVITATION", 1, "Activa tu cuenta en AccessQR",
                        Layout("""
                            <p>{{companyName}} te registró como anfitrión en AccessQR, la plataforma de visitas de Dollarcity. Con tu cuenta podrás crear solicitudes de visita para tus visitantes.</p>
                            <p>Tu usuario: {{recipientEmail}}</p>
                            """, "Activar mi cuenta", ActivationClosing), CreatedAt, "Equipo AccessQR" }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var id in new[] { BuildingId, TenantId, HostId })
                migrationBuilder.DeleteData(schema: "notifications", table: "Templates", keyColumn: "Id", keyValue: id);

            RenameInvitationTypes(migrationBuilder, reverse: true);

            migrationBuilder.DropIndex(
                name: "IX_Notifications_IdempotencyKey",
                schema: "notifications",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                schema: "notifications",
                table: "Notifications");
        }

        private static void RenameInvitationTypes(MigrationBuilder migrationBuilder, bool reverse)
        {
            foreach (var table in new[] { "Templates", "Notifications", "Attempts" })
            {
                foreach (var (oldCode, newCode) in new[]
                {
                    ("BuildingAdministratorInvitation", "BUILDING_ADMIN_INVITATION"),
                    ("TenantAdministratorInvitation", "TENANT_ADMIN_INVITATION"),
                    ("ExternalHostInvitation", "EXTERNAL_HOST_INVITATION")
                })
                {
                    var (from, to) = reverse ? (newCode, oldCode) : (oldCode, newCode);
                    migrationBuilder.Sql($"UPDATE [notifications].[{table}] SET [Type] = N'{to}' WHERE [Type] = N'{from}';");
                }
            }
        }

        private const string ActivationClosing = """
            <p>El enlace es de un solo uso y vence el {{expiresAt}}. Si vence, pide a quien te registró que te reenvíe la invitación.</p>
            <p>Al ingresar por primera vez configurarás Microsoft Authenticator para el código de un solo uso.</p>
            """;

        private static string Layout(string content, string button, string closing) => $$$"""
            <!doctype html>
            <html lang="es">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0;padding:24px;background-color:#f0f0f0;color:#000;font-family:Roboto,Arial,sans-serif">
              <div style="max-width:600px;margin:0 auto;background-color:#fff">
                <div style="padding:20px 24px;background-color:#008755;color:#fff;font-size:24px;font-weight:bold">AccessQR</div>
                <div style="padding:24px">
                  <p>Hola {{firstName}} {{lastName}}:</p>
                  {{{content}}}
                  <p><a href="{{link}}" style="display:inline-block;padding:12px 20px;background-color:#008755;color:#fff;text-decoration:none">{{{button}}}</a></p>
                  <p style="overflow-wrap:anywhere">{{link}}</p>
                  {{{closing}}}
                  <p>Gracias,<br>Equipo AccessQR</p>
                </div>
                <div style="padding:16px 24px;border-top:1px solid #f0f0f0;font-size:12px">Este es un correo automático de AccessQR. Por favor, no respondas a este mensaje.</div>
              </div>
            </body>
            </html>
            """;
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.Notifications.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPasswordEmailNotifications : Migration
    {
        private static readonly Guid ResetTemplateId = new("01a27704-a5b8-732b-8a33-79e1b3a8573b");
        private static readonly Guid ChangedTemplateId = new("01a27704-a5b8-7ba8-825a-e3a8acaafa54");
        private static readonly DateTimeOffset CreatedAt = new(2026, 12, 15, 0, 5, 23, TimeSpan.Zero);
        private const string Author = "Equipo AccessQR";

        private const string EmailHeader = """
            <!doctype html>
            <html lang="es">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0;padding:80px 16px;background:#f0f0f0;color:#000;font:16px/1.5 Roboto,Arial,sans-serif">
            <div style="max-width:440px;margin:0 auto;background:#fff;border-radius:8px;overflow:hidden;border-bottom:8px solid #008755">
            <div style="background:#008755;color:#fff;font-size:24px;font-weight:bold;padding:10px 24px">AccessQR</div>
            <div style="padding:24px 40px;overflow-wrap:anywhere">
            <p>Hola, {{firstName}} {{lastName}}.</p>
            """;

        private const string EmailFooter = """
            <p>Gracias,<br>Equipo AccessQR</p>
            <p style="font-size:13px">Este es un correo automático de AccessQR. Por favor, no respondas a este mensaje.</p>
            </div>
            </div>
            </body>
            </html>
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                schema: "notifications",
                table: "Notifications",
                type: "nvarchar(97)",
                maxLength: 97,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_Type_IdempotencyKey",
                schema: "notifications",
                table: "Notifications",
                columns: new[] { "Type", "IdempotencyKey" },
                unique: true,
                filter: "[IdempotencyKey] IS NOT NULL");

            migrationBuilder.InsertData(
                schema: "notifications",
                table: "Templates",
                columns: new[] { "Id", "Type", "Version", "Subject", "HtmlBody", "CreatedAt", "Author" },
                values: new object[,]
                {
                    {
                        ResetTemplateId, "PASSWORD_RESET", 1, "Cambio de contraseña – Access QR",
                        EmailHeader + """
                        <p>Recibimos tu solicitud para cambiar tu contraseña de AccessQR.</p>
                        <p>Usa el siguiente enlace para continuar con el proceso:</p>
                        <p><a href="{{resetLink}}" style="display:inline-block;background:#008755;color:#fff;padding:10px 16px;text-decoration:none;border-radius:4px">Cambiar contraseña</a></p>
                        <p style="overflow-wrap:anywhere">{{resetLink}}</p>
                        <p>El enlace es de un solo uso y vence el {{expiresAt}}. Si tu cuenta estaba bloqueada, se desbloqueará al crear tu nueva contraseña.</p>
                        <p>Si no solicitaste este cambio, ignora este correo: tu contraseña actual sigue vigente.</p>
                        <p>Si necesitas apoyo adicional o tienes algún inconveniente, puedes comunicarte con tu persona de contacto.</p>
                        """ + EmailFooter,
                        CreatedAt, Author
                    },
                    {
                        ChangedTemplateId, "PASSWORD_CHANGED", 1, "Confirmación de cambio de contraseña – Access QR",
                        EmailHeader + """
                        <p>Te confirmamos que la contraseña de tu cuenta de AccessQR ({{email}}) se cambió el {{changedAt}}.</p>
                        <p>Si no realizaste este cambio, recupera tu acceso desde "¿Olvidaste tu contraseña?" en la página de inicio de sesión y comunícate con tu persona de contacto.</p>
                        <p><a href="{{baseUrl}}" style="display:inline-block;background:#008755;color:#fff;padding:10px 16px;text-decoration:none;border-radius:4px">Ir a AccessQR</a></p>
                        <p style="overflow-wrap:anywhere">{{baseUrl}}</p>
                        """ + EmailFooter,
                        CreatedAt, Author
                    }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(schema: "notifications", table: "Templates",
                keyColumn: "Id", keyValues: new object[] { ResetTemplateId, ChangedTemplateId });

            migrationBuilder.DropIndex(
                name: "IX_Notifications_Type_IdempotencyKey",
                schema: "notifications",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                schema: "notifications",
                table: "Notifications");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessQr.IdentityAccess.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRolePermissionMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Description",
                schema: "identity_access",
                table: "Permissions",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Group",
                schema: "identity_access",
                table: "Permissions",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE p
                SET p.[Description] = copy.[Description], p.[Group] = copy.[Group]
                FROM [identity_access].[Permissions] p
                INNER JOIN [identity_access].[PermissionModules] m ON m.[Id] = p.[ModuleId]
                INNER JOIN (VALUES
                    ('ROLES_ADMINISTRATION', 'READ', N'Permite ver el módulo de Role Management y su pantalla principal.', N'Acciones primarias'),
                    ('ROLES_ADMINISTRATION', 'CREATE', N'Permite ver y utilizar el botón “Crear rol”. Requiere tener el permiso Ver activo para poder realizar una acción.', N'Acciones primarias'),
                    ('ROLES_ADMINISTRATION', 'UPDATE', N'Permite editar un rol y sus permisos (agregar o quitar permisos). Requiere tener el permiso Ver activo para poder realizar una acción.', N'Acciones primarias'),
                    ('ROLES_ADMINISTRATION', 'ACTIVATE', N'Permite cambiar el estado de un rol a activo. Requiere Ver inactivo.', N'Acciones secundarias'),
                    ('ROLES_ADMINISTRATION', 'DEACTIVATE', N'Permite cambiar el estado de un rol a inactivo. Requiere Ver activo.', N'Acciones secundarias'),
                    ('ROLES_ADMINISTRATION', 'ARCHIVE', N'Permite mover un rol a Archivado (sin acceso) según políticas del sistema. Requiere Ver activo.', N'Acciones secundarias'),
                    ('ROLES_ADMINISTRATION', 'UNARCHIVE', N'Permite mover un rol a Activo (sin acceso) y restaurarlo a activo según políticas del sistema. Requiere Ver archivados.', N'Acciones secundarias'),
                    ('USERS_ADMINISTRATION', 'READ', N'Permite ver el módulo de User Management y la lista de usuarios del inquilino/empresa.', N'Acciones primarias'),
                    ('USERS_ADMINISTRATION', 'CREATE', N'Permite crear nuevos usuarios (alta manual, invitación o asignación de rol). Requiere tener Ver activo.', N'Acciones primarias'),
                    ('USERS_ADMINISTRATION', 'UPDATE', N'Permite editar datos permitidos del usuario (p. ej., rol y departamento). El correo y datos provenientes de AD pueden estar bloqueados según política. Requiere Ver activo.', N'Acciones primarias'),
                    ('USERS_ADMINISTRATION', 'ACTIVATE', N'Permite cambiar el estado de un usuario a activo. Requiere Ver inactivo.', N'Acciones secundarias'),
                    ('USERS_ADMINISTRATION', 'DEACTIVATE', N'Permite cambiar el estado de un usuario a inactivo. Requiere Ver activo.', N'Acciones secundarias'),
                    ('USERS_ADMINISTRATION', 'ARCHIVE', N'Permite mover un usuario a Archivado (sin acceso) según políticas del sistema. Requiere Ver activo.', N'Acciones secundarias'),
                    ('USERS_ADMINISTRATION', 'UNARCHIVE', N'Permite mover un usuario a Activo (sin acceso) y restaurarlo a activo según políticas del sistema. Requiere Ver archivados.', N'Acciones secundarias'),
                    ('BUILDING_ADMINS_ADMINISTRATION', 'READ', N'Permite ver el módulo de Administración de Edificio y la lista de administradores/empresas.', NULL),
                    ('BUILDING_ADMINS_ADMINISTRATION', 'CREATE', N'Permite crear nuevos usuarios (alta manual, invitación o asignación de administradores). Requiere tener Ver activo.', NULL),
                    ('BUILDING_ADMINS_ADMINISTRATION', 'UPDATE', N'Permite editar datos permitidos del usuario.El correo y datos provenientes de AD pueden estar bloqueados según política. Requiere Ver activo.', NULL),
                    ('VISIT_FORM_CONFIGURATION', 'READ', N'Permite ver los campos requeridos del formulario para solicitud de códigos QR.', NULL),
                    ('VISIT_FORM_CONFIGURATION', 'UPDATE', N'Permite editar los campos requeridos del formulario para solicitud de códigos QR.', NULL),
                    ('CATALOGS', 'READ_BUILDINGS', N'Permite visualizar el módulo Catálogos → Edificios y su tabla principal.', NULL),
                    ('CATALOGS', 'UPDATE_BUILDINGS', N'Permite crear y editar edificios del tenant, así como activar/desactivar un edificio.', NULL),
                    ('CATALOGS', 'READ_HIKCENTRAL_PROFILES', N'Permite visualizar el módulo Catálogos → HikCentral y su tabla principal.', NULL),
                    ('CATALOGS', 'UPDATE_HIKCENTRAL_PROFILES', N'Permite crear y asignar aprobadores en el módulo Catálogos → HikCentral.', NULL),
                    ('CATALOGS', 'ASSIGN_AREA_HIKCENTRAL_PROFILES', N'Permite asignar áreas a los perfiles en el módulo Catálogos → HikCentral. Requiere Ver activo.', NULL),
                    ('HISTORY', 'READ_LOGIN_HISTORY', N'Permite consultar el historial de inicios/cierres de sesión (fecha/hora, IP/origen, resultado) de los usuarios del tenant.', NULL),
                    ('HISTORY', 'READ_QR_HISTORY', N'Permite consultar y exportar el uso de QR (fecha/hora, punto de control, resultado, anomalías) del tenant.', NULL),
                    ('HISTORY', 'READ_APPROVAL_HISTORY', N'Permite ver la auditoría de aprobaciones/rechazos y solicitudes de cambios en el flujo de visitas.', NULL)
                ) copy ([ModuleCode], [Action], [Description], [Group])
                    ON copy.[ModuleCode] = m.[Code] AND copy.[Action] = p.[Action];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Description",
                schema: "identity_access",
                table: "Permissions");

            migrationBuilder.DropColumn(
                name: "Group",
                schema: "identity_access",
                table: "Permissions");
        }
    }
}

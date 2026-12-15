namespace AccessQr.Notifications;

public enum NotificationType
{
    BuildingAdministratorInvitation,
    TenantAdministratorInvitation,
    ExternalHostInvitation,
    BUILDING_ADMIN_DISABLED_AD,
    BUILDING_ADMIN_PRINCIPAL_MISSING,
    APPROVER_DISABLED_AD,
    DirectoryJobAborted,
    REQUEST_APPROVED,
    REQUEST_REJECTED,
    VisitorQrCode,
    QrGenerationFailed,
    PasswordReset,
    PasswordChangeConfirmation,
    HikCentralProfileMonitoringResult,
    DeliveryPermanentlyFailed,
    EmailServiceDegraded
}

internal static class NotificationTypeCode
{
    internal const string BuildingAdministratorInvitation = "BUILDING_ADMIN_INVITATION";
    internal const string TenantAdministratorInvitation = "TENANT_ADMIN_INVITATION";
    internal const string ExternalHostInvitation = "EXTERNAL_HOST_INVITATION";

    internal static string For(NotificationType type) => type switch
    {
        NotificationType.BuildingAdministratorInvitation => BuildingAdministratorInvitation,
        NotificationType.TenantAdministratorInvitation => TenantAdministratorInvitation,
        NotificationType.ExternalHostInvitation => ExternalHostInvitation,
        _ => type.ToString()
    };

    internal static NotificationType Parse(string code) => code switch
    {
        BuildingAdministratorInvitation => NotificationType.BuildingAdministratorInvitation,
        TenantAdministratorInvitation => NotificationType.TenantAdministratorInvitation,
        ExternalHostInvitation => NotificationType.ExternalHostInvitation,
        _ => Enum.Parse<NotificationType>(code)
    };
}

public enum NotificationStatus
{
    Pending,
    Sent,
    Undeliverable,
    PermanentlyFailed,
    Suppressed,
    Cancelled
}

namespace AccessQr.Notifications;

public enum NotificationType
{
    BuildingAdministratorInvitation,
    TenantAdministratorInvitation,
    ExternalHostInvitation,
    BUILDING_ADMIN_DISABLED_AD,
    BUILDING_ADMIN_PRINCIPAL_MISSING,
    APPROVER_DISABLED_AD,
    DIRECTORY_RUN_ABORTED,
    REQUEST_APPROVED,
    REQUEST_REJECTED,
    VisitorQrCode,
    QR_GENERATION_FAILED,
    PasswordReset,
    PasswordChangeConfirmation,
    HIKCENTRAL_PROFILE_SYNC_RESULT,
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
        "DirectoryJobAborted" => NotificationType.DIRECTORY_RUN_ABORTED,
        "QrGenerationFailed" => NotificationType.QR_GENERATION_FAILED,
        "HikCentralProfileMonitoringResult" => NotificationType.HIKCENTRAL_PROFILE_SYNC_RESULT,
        _ => Enum.Parse<NotificationType>(code)
    };

    internal static bool IsAdminRunAlert(NotificationType type) => type is
        NotificationType.BUILDING_ADMIN_DISABLED_AD or NotificationType.BUILDING_ADMIN_PRINCIPAL_MISSING
        or NotificationType.APPROVER_DISABLED_AD or NotificationType.DIRECTORY_RUN_ABORTED
        or NotificationType.QR_GENERATION_FAILED or NotificationType.HIKCENTRAL_PROFILE_SYNC_RESULT;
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

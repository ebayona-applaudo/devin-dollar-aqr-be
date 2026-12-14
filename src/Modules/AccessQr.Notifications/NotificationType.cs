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
    RequestApproved,
    RequestRejected,
    VisitorQrCode,
    QrGenerationFailed,
    PasswordReset,
    PasswordChangeConfirmation,
    HikCentralProfileMonitoringResult,
    DeliveryPermanentlyFailed,
    EmailServiceDegraded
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

namespace AccessQr.Notifications;

internal sealed record DeliveryDecision(NotificationStatus Status, DateTimeOffset? RetryAt, bool Alert)
{
    internal static bool IsAlert(NotificationType type) =>
        type is NotificationType.DeliveryPermanentlyFailed or NotificationType.EmailServiceDegraded;

    internal static bool CanRaiseServiceAlert(NotificationType type) =>
        !IsAlert(type) && !NotificationTypeCode.IsAdminRunAlert(type);

    internal static DeliveryDecision For(NotificationType type, NotificationSendResult result, bool canRetry,
        int attempts, TimeSpan[] delays, DateTimeOffset at)
    {
        var alert = IsAlert(type);
        return result switch
        {
            NotificationSendResult.Sent => new(NotificationStatus.Sent, null, false),
            NotificationSendResult.PermanentFailure when !alert => new(NotificationStatus.Undeliverable, null, false),
            NotificationSendResult.TransientFailure when canRetry && attempts > 0 && attempts <= delays.Length =>
                new(NotificationStatus.Pending, at + delays[attempts - 1], false),
            _ => new(NotificationStatus.PermanentlyFailed, null, canRetry && CanRaiseServiceAlert(type))
        };
    }
}

using AccessQr.Notifications.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AccessQr.Notifications;

public static class NotificationRegistration
{
    public static IServiceCollection AddNotifications(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SmtpOptions>().BindConfiguration(SmtpOptions.Section);
        services.AddOptions<NotificationOptions>().BindConfiguration(NotificationOptions.Section)
            .Validate(options => options.Language == "es", "Email:Language must be es.").ValidateOnStart();
        var protection = services.AddDataProtection().SetApplicationName("AccessQr.Notifications");
        if (configuration[$"{NotificationOptions.Section}:KeyRingPath"] is { Length: > 0 } path)
            protection.PersistKeysToFileSystem(new DirectoryInfo(path));

        services.AddScoped<SmtpNotificationSender>();
        services.AddSingleton<NotificationsContextFactory>();
        services.AddScoped<NotificationDelivery>();
        services.AddScoped<NotificationService>();
        services.AddScoped<InvitationNotifications>();
        return services;
    }
}

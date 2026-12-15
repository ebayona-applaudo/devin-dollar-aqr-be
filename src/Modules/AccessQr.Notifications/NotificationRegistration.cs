using AccessQr.Notifications.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AccessQr.Notifications;

public static class NotificationRegistration
{
    public static IServiceCollection AddNotifications(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SmtpOptions>().BindConfiguration(SmtpOptions.Section);
        services.AddOptions<NotificationOptions>().BindConfiguration(NotificationOptions.Section)
            .PostConfigure(options =>
            {
                if (!configuration.GetSection("Email:RetryDelays").Exists())
                    options.RetryDelays = NotificationOptions.DefaultRetryDelays();
            })
            .Validate(options => options.MaxConcurrency > 0, "Email:MaxConcurrency must be positive.")
            .Validate(options => options.DegradationThreshold >= TimeSpan.Zero,
                "Email:DegradationThreshold must not be negative.")
            .Validate(options => options.RetryDelays.All(delay => delay > TimeSpan.Zero),
                "Email:RetryDelays must be positive.")
            .Validate(options => options.Language == "es", "Email:Language must be es.").ValidateOnStart();
        var protection = services.AddDataProtection().SetApplicationName("AccessQr.Notifications");
        if (configuration[$"{NotificationOptions.Section}:KeyRingPath"] is { Length: > 0 } path)
            protection.PersistKeysToFileSystem(new DirectoryInfo(path));

        services.AddSingleton<INotificationTransport, SmtpNotificationSender>();
        services.AddScoped<RecipientEligibility>();
        services.AddSingleton<NotificationsContextFactory>();
        services.AddScoped<NotificationDelivery>();
        services.AddScoped<NotificationQueue>();
        services.AddScoped<NotificationService>();
        services.AddScoped<InvitationNotifications>();
        services.AddScoped<AdminAlertNotifications>();
        services.AddHealthChecks().AddCheck<EmailHealthCheck>("email", failureStatus: HealthStatus.Degraded);
        return services;
    }
}

using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Notifications.Persistence;

public sealed class NotificationsDbContext(DbContextOptions<NotificationsDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "notifications";
}

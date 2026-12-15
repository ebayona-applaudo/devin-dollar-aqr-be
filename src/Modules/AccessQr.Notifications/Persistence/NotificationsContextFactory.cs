using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AccessQr.Notifications.Persistence;

public sealed class NotificationsContextFactory(IConfiguration configuration)
{
    internal NotificationsDbContext Create() => new(new DbContextOptionsBuilder<NotificationsDbContext>()
        .UseSqlServer(configuration.GetConnectionString("accessqr")).Options);
}

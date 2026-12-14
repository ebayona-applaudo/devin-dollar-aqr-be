using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Persistence;

public sealed class IdentityAccessDbContext(DbContextOptions<IdentityAccessDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "identity_access";
}

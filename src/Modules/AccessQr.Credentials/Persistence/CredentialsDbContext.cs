using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Credentials.Persistence;

public sealed class CredentialsDbContext(DbContextOptions<CredentialsDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "credentials";
}

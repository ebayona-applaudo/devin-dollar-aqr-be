using Microsoft.EntityFrameworkCore;

namespace AccessQr.SharedKernel.Persistence;

public sealed class BusinessCodeDbContext(DbContextOptions<BusinessCodeDbContext> options) : DbContext(options)
{
    public const string Schema = "identifiers";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        foreach (var kind in Enum.GetValues<BusinessCodeKind>())
        {
            modelBuilder.HasSequence<long>(kind.ToString(), Schema)
                .StartsAt(kind == BusinessCodeKind.BackofficeUser ? 1001 : 1);
        }
    }
}

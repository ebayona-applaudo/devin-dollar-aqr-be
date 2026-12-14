using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Visits.Persistence;

public sealed class VisitsDbContext(DbContextOptions<VisitsDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "visits";
}

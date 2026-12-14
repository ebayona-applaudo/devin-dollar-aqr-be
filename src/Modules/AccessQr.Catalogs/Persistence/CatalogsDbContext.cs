using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public sealed class CatalogsDbContext(DbContextOptions<CatalogsDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "catalogs";
}

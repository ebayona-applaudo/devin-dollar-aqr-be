using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.People.Persistence;

public sealed class PeopleDbContext(DbContextOptions<PeopleDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "people";
}

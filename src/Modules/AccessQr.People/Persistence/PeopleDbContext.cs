using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.People.Persistence;

public sealed class PeopleDbContext(DbContextOptions<PeopleDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "people";
    public DbSet<BuildingAdministrator> BuildingAdministrators => Set<BuildingAdministrator>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        var assignment = modelBuilder.Entity<BuildingAdministrator>();
        assignment.ToTable(table => table.HasCheckConstraint("CK_BuildingAdministrators_Assignment",
            "([AssignmentState] = 'ASSIGNED' AND [BuildingId] IS NOT NULL AND [Type] IS NOT NULL) OR " +
            "([AssignmentState] = 'PENDING_ASSIGNMENT' AND [BuildingId] IS NULL AND [Type] IS NULL)"));
        assignment.Property(row => row.Code).HasMaxLength(32);
        assignment.Property(row => row.Type).HasConversion<string>().HasMaxLength(16);
        assignment.Property(row => row.AssignmentState).HasConversion<string>().HasMaxLength(24);
        assignment.Property(row => row.InvitationStatus).HasConversion<string>().HasMaxLength(16);
        assignment.Property(row => row.InvitationLinkHash).HasMaxLength(64);
        assignment.HasIndex(row => row.Code).IsUnique();
        assignment.HasIndex(row => new { row.BuildingId, row.UserId }).IsUnique()
            .HasFilter("[BuildingId] IS NOT NULL");
        assignment.HasIndex(row => row.BuildingId).IsUnique().HasFilter("[Type] = 'PRINCIPAL'");
        assignment.HasIndex(row => row.UserId, "IX_BuildingAdministrators_PendingUser").IsUnique()
            .HasFilter("[BuildingId] IS NULL");
        assignment.HasIndex(row => row.UserId);
    }
}

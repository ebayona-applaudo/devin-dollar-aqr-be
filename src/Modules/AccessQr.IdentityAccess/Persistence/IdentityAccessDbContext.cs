using AccessQr.IdentityAccess.Domain;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Persistence;

public sealed class IdentityAccessDbContext(DbContextOptions<IdentityAccessDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "identity_access";

    public DbSet<User> Users => Set<User>();
    public DbSet<PasswordLink> PasswordLinks => Set<PasswordLink>();
    public DbSet<BackofficeRole> BackofficeRoles => Set<BackofficeRole>();
    public DbSet<PermissionModule> PermissionModules => Set<PermissionModule>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var user = modelBuilder.Entity<User>();
        user.Property(u => u.Email).HasMaxLength(256);
        user.HasIndex(u => u.Email).IsUnique();
        user.Property(u => u.BusinessCode).HasMaxLength(32);
        user.HasIndex(u => u.BusinessCode).IsUnique().HasFilter("[BusinessCode] IS NOT NULL");
        user.Property(u => u.GivenName).HasMaxLength(128);
        user.Property(u => u.Surname).HasMaxLength(128);
        user.Property(u => u.Department).HasMaxLength(128);
        user.Property(u => u.Origin).HasConversion<string>().HasMaxLength(16);
        user.Property(u => u.Status).HasConversion<string>().HasMaxLength(16);
        user.Property(u => u.CreatedAt).HasDefaultValueSql("SYSUTCDATETIME()");
        user.Property(u => u.UpdatedAt).HasDefaultValueSql("SYSUTCDATETIME()");
        user.Property(u => u.KeycloakId).HasMaxLength(64);
        user.HasIndex(u => u.KeycloakId).IsUnique().HasFilter("[KeycloakId] IS NOT NULL");
        user.HasMany(u => u.Roles).WithOne().HasForeignKey(link => link.UserId).OnDelete(DeleteBehavior.Cascade);
        user.Navigation(u => u.Roles).UsePropertyAccessMode(PropertyAccessMode.Field);

        var passwordLink = modelBuilder.Entity<PasswordLink>();
        passwordLink.Property(item => item.Hash).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        passwordLink.HasIndex(item => item.Hash).IsUnique();
        passwordLink.HasIndex(item => item.UserId);
        passwordLink.Property(item => item.Purpose).HasConversion<string>().HasMaxLength(16);
        passwordLink.HasOne<User>().WithMany().HasForeignKey(item => item.UserId);

        var link = modelBuilder.Entity<UserRole>();
        link.ToTable("UserRoles");
        link.HasKey(l => new { l.UserId, l.RoleId });
        link.HasOne<BackofficeRole>().WithMany().HasForeignKey(l => l.RoleId).OnDelete(DeleteBehavior.Restrict);

        var role = modelBuilder.Entity<BackofficeRole>();
        role.Property(r => r.Name).HasMaxLength(128).UseCollation(ListQuery.TextCollation);
        role.HasIndex(r => r.Name).IsUnique();
        role.Property(r => r.Description).HasMaxLength(512);
        role.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
        role.Property(r => r.Version).IsConcurrencyToken();

        var module = modelBuilder.Entity<PermissionModule>();
        module.Property(m => m.Code).HasMaxLength(64);
        module.Property(m => m.Name).HasMaxLength(128);
        module.HasIndex(m => m.Code).IsUnique();

        var permission = modelBuilder.Entity<Permission>();
        permission.Property(p => p.Action).HasMaxLength(64);
        permission.Property(p => p.Label).HasMaxLength(128);
        permission.Property(p => p.RequiredAction).HasMaxLength(64);
        permission.Property(p => p.Description).HasMaxLength(512);
        permission.Property(p => p.Group).HasMaxLength(64);
        permission.HasIndex(p => new { p.ModuleId, p.Action }).IsUnique();
        permission.HasOne(p => p.Module).WithMany().HasForeignKey(p => p.ModuleId);

        var grant = modelBuilder.Entity<RolePermission>();
        grant.HasKey(g => new { g.RoleId, g.PermissionId });
        grant.HasOne<BackofficeRole>().WithMany().HasForeignKey(g => g.RoleId);
        grant.HasOne(g => g.Permission).WithMany().HasForeignKey(g => g.PermissionId);
    }
}

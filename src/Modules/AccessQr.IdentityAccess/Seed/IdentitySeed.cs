using System.Text.Json;
using System.Text.Json.Serialization;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Seed;

public sealed record IdentitySeed(IReadOnlyList<SeedRole> BackofficeRoles, IReadOnlyList<SeedUser> Users)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static IdentitySeed Load(string path)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"Seed file '{path}' (Seed:Path) was not found.");

        using var stream = File.OpenRead(path);
        var seed = JsonSerializer.Deserialize<IdentitySeed>(stream, Json)
            ?? throw new InvalidOperationException($"Seed file '{path}' is empty.");
        seed.Validate(path);
        return seed;
    }

    private const string AuditCorrelationId = "identity-seed";

    public async Task ApplyAsync(IdentityAccessDbContext db, IBusinessCodeGenerator businessCodes, IAuditWriter audit,
        CancellationToken cancellationToken = default)
    {
        var roles = await db.BackofficeRoles.ToDictionaryAsync(role => role.Name, cancellationToken);
        foreach (var seedRole in BackofficeRoles.Where(role => !roles.ContainsKey(role.Name)))
        {
            var role = new BackofficeRole(seedRole.Name, seedRole.Description, seedRole.Status, seedRole.Protected);
            db.BackofficeRoles.Add(role);
            roles.Add(role.Name, role);
            Audit(nameof(BackofficeRole), role.Id, seedRole);
        }

        var existing = await db.Users.Select(user => user.Email).ToListAsync(cancellationToken);
        var emails = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var seedUser in Users.Where(user => !emails.Contains(user.Email)))
        {
            var businessCode = seedUser.BackofficeRoles.Count > 0
                ? await businessCodes.NextAsync(BusinessCodeKind.BackofficeUser, cancellationToken: cancellationToken)
                : null;
            var user = new User(seedUser.Email, seedUser.GivenName, seedUser.Surname, seedUser.Department,
                seedUser.Origin, seedUser.Status, businessCode);
            foreach (var roleName in seedUser.BackofficeRoles)
                user.AssignRole(roles[roleName]);
            db.Users.Add(user);
            Audit(nameof(User), user.Id, new { user.Email, user.Origin, user.Status, user.BusinessCode, seedUser.BackofficeRoles });
        }

        await db.SaveChangesAsync(cancellationToken);

        void Audit(string entityType, Guid id, object after) =>
            audit.Append(db, new AuditChange(AuditChange.SystemActor, "seed", entityType, id.ToString(), null,
                JsonSerializer.Serialize(after, Json), null, AuditCorrelationId));
    }

    private void Validate(string path)
    {
        var roleNames = BackofficeRoles.Select(role => role.Name).ToHashSet(StringComparer.Ordinal);
        if (roleNames.Count != BackofficeRoles.Count)
            throw new InvalidOperationException($"Seed file '{path}' repeats a Backoffice role name.");

        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in Users)
        {
            if (string.IsNullOrWhiteSpace(user.Email) || !emails.Add(user.Email))
                throw new InvalidOperationException($"Seed file '{path}' has a missing or repeated email '{user.Email}'.");
            if (user.BackofficeRoles.FirstOrDefault(role => !roleNames.Contains(role)) is { } unknown)
                throw new InvalidOperationException($"Seed file '{path}' assigns unknown role '{unknown}' to '{user.Email}'.");
        }
    }
}

public sealed record SeedRole(string Name, string Description, RoleStatus Status, bool Protected);

public sealed record SeedUser(string Email, string GivenName, string Surname, string? Department,
    UserOrigin Origin, UserStatus Status, IReadOnlyList<string> BackofficeRoles);

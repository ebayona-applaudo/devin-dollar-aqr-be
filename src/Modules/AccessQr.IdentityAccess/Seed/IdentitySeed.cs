using System.Text.Json;
using System.Text.Json.Serialization;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Seed;

public sealed record IdentitySeed(IReadOnlyList<SeedRole> BackofficeRoles, IReadOnlyList<SeedUser> Users,
    IReadOnlyList<SeedPermissionModule>? PermissionModules = null)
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
        IUtcClock clock, CancellationToken cancellationToken = default)
    {
        var roles = await db.BackofficeRoles.ToDictionaryAsync(role => role.Name, cancellationToken);
        foreach (var seedRole in BackofficeRoles.Where(role => !roles.ContainsKey(role.Name)))
        {
            var role = new BackofficeRole(seedRole.Name, seedRole.Description, seedRole.Status, seedRole.Protected,
                clock.UtcNow);
            db.BackofficeRoles.Add(role);
            roles.Add(role.Name, role);
            Audit(nameof(BackofficeRole), role.Id, seedRole);
        }

        var modules = await db.PermissionModules.ToDictionaryAsync(module => module.Code, cancellationToken);
        var actions = (await db.Permissions.ToListAsync(cancellationToken))
            .ToDictionary(action => (action.ModuleId, action.Action));
        var catalog = new Dictionary<string, Permission>(StringComparer.Ordinal);
        foreach (var (seedModule, index) in (PermissionModules ?? []).Select((module, index) => (module, index)))
        {
            if (!modules.TryGetValue(seedModule.Code, out var module))
            {
                module = new PermissionModule(seedModule.Code, seedModule.Name, index);
                db.PermissionModules.Add(module);
                Audit(nameof(PermissionModule), module.Id, new { module.Code, module.Name, module.Order });
            }

            foreach (var (seedAction, order) in seedModule.Actions.Select((action, order) => (action, order)))
            {
                if (!actions.TryGetValue((module.Id, seedAction.Action), out var action))
                {
                    action = new Permission(module.Id, seedAction.Action, seedAction.Label, order, seedAction.RequiredAction,
                        seedAction.Description, seedAction.Group);
                    db.Permissions.Add(action);
                    Audit(nameof(Permission), action.Id,
                        new { module.Code, action.Action, action.Label, action.Order, action.RequiredAction,
                            action.Description, action.Group });
                }
                catalog.Add($"{module.Code}:{action.Action}", action);
            }
        }

        var initializedGrants = (await db.Set<AuditRecord>()
            .Where(record => record.Action == "seed" && record.EntityType == nameof(RolePermission))
            .Select(record => record.EntityId).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var existingGrants = (await db.RolePermissions.ToListAsync(cancellationToken))
            .GroupBy(grant => grant.RoleId)
            .ToDictionary(group => group.Key, group => group.Select(grant => grant.PermissionId).ToHashSet());
        foreach (var seedRole in BackofficeRoles)
        {
            var role = roles[seedRole.Name];
            if (initializedGrants.Contains(role.Id.ToString()))
                continue;
            IEnumerable<string> permissions = seedRole.AllPermissions ? catalog.Keys : seedRole.Permissions ?? [];
            var granted = existingGrants.GetValueOrDefault(role.Id);
            var added = permissions.Where(code => granted?.Contains(catalog[code].Id) != true).ToArray();
            if (added.Length == 0)
                continue;
            db.RolePermissions.AddRange(added.Select(code => new RolePermission(role.Id, catalog[code].Id)));
            Audit(nameof(RolePermission), role.Id, new { role.Name, Permissions = added });
        }

        var existing = await db.Users.Select(user => user.Email).ToListAsync(cancellationToken);
        var emails = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var seedUser in Users.Where(user => !emails.Contains(user.Email)))
        {
            var businessCode = seedUser.BackofficeRoles.Count > 0
                ? await businessCodes.NextAsync(BusinessCodeKind.BackofficeUser, cancellationToken: cancellationToken)
                : null;
            var createdAt = clock.UtcNow;
            var user = new User(seedUser.Email, seedUser.GivenName, seedUser.Surname, seedUser.Department,
                seedUser.Origin, seedUser.Status, businessCode, createdAt,
                archivedAt: seedUser.Status == UserStatus.Archived ? createdAt : null);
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

        var codes = new HashSet<string>(StringComparer.Ordinal);
        var modules = PermissionModules ?? [];
        if (modules.Select(module => module.Code).Distinct(StringComparer.Ordinal).Count() != modules.Count)
            throw new InvalidOperationException($"Seed file '{path}' repeats a permission module.");
        foreach (var module in modules)
        {
            var actions = module.Actions.ToDictionary(action => action.Action, StringComparer.Ordinal);
            foreach (var action in module.Actions)
            {
                codes.Add($"{module.Code}:{action.Action}");
                if (action.RequiredAction is { } required &&
                    (!actions.TryGetValue(required, out var prerequisite) || prerequisite.RequiredAction is not null))
                    throw new InvalidOperationException($"Seed file '{path}' has an invalid base permission in '{module.Code}'.");
            }
        }
        foreach (var role in BackofficeRoles)
        {
            if (role.Permissions is { } grants && (grants.Distinct(StringComparer.Ordinal).Count() != grants.Count
                || grants.Any(code => !codes.Contains(code))))
                throw new InvalidOperationException($"Seed file '{path}' has duplicate or unknown grants for '{role.Name}'.");
        }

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

public sealed record SeedRole(string Name, string Description, RoleStatus Status, bool Protected,
    bool AllPermissions, IReadOnlyList<string>? Permissions);

public sealed record SeedPermissionModule(string Code, string Name, IReadOnlyList<SeedPermission> Actions);

public sealed record SeedPermission(string Action, string Label, string? RequiredAction,
    string Description = "", string? Group = null);

public sealed record SeedUser(string Email, string GivenName, string Surname, string? Department,
    UserOrigin Origin, UserStatus Status, IReadOnlyList<string> BackofficeRoles);

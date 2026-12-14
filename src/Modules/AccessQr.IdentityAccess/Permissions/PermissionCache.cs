using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace AccessQr.IdentityAccess.Permissions;

public sealed class PermissionCacheOptions
{
    public const string Section = "PermissionCache";
    public int TtlSeconds { get; init; } = 300;
}

public sealed class PermissionCache(IMemoryCache cache, IUtcClock clock, IOptions<PermissionCacheOptions> options)
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    public async Task<EffectivePermissions> GetAsync(Guid userId, Func<Task<EffectivePermissions>> load,
        CancellationToken cancellationToken)
    {
        var key = Key(userId);
        if (TryGet(key, out var cached))
            return cached!;

        var gate = Gate(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (TryGet(key, out cached))
                return cached!;

            var result = await load();
            var ttl = options.Value.TtlSeconds;
            var now = clock.UtcNow;
            result = result with { GeneratedAt = now, Cache = new PermissionCacheInfo(now.AddSeconds(ttl), ttl) };
            using var entry = cache.CreateEntry(key);
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(ttl);
            entry.Value = result;
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task RemoveAsync(Guid userId, CancellationToken cancellationToken)
    {
        var gate = Gate(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            cache.Remove(Key(userId));
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryGet((Type, Guid) key, out EffectivePermissions? result) =>
        cache.TryGetValue(key, out result) && result is not null && result.Cache.ExpiresAt > clock.UtcNow;

    private SemaphoreSlim Gate(Guid userId) => _locks[(int)((uint)userId.GetHashCode() % (uint)_locks.Length)];

    private static (Type, Guid) Key(Guid userId) => (typeof(PermissionCache), userId);
}

public sealed class PermissionCacheEviction(IdentityAccessDbContext db, PermissionCache cache)
{
    public async Task EvictAsync(PermissionChange change, CancellationToken cancellationToken = default)
    {
        var users = change switch
        {
            PermissionChange.User user => [user.Id],
            PermissionChange.Role role => await db.Set<Domain.UserRole>().Where(link => link.RoleId == role.Id)
                .Select(link => link.UserId).ToArrayAsync(cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        foreach (var id in users)
            await cache.RemoveAsync(id, cancellationToken);
    }
}

public abstract record PermissionChange
{
    private PermissionChange() { }

    public sealed record User(Guid Id) : PermissionChange;
    public sealed record Role(Guid Id) : PermissionChange;
}

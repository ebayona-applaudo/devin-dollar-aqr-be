using System.Data;
using System.Text.Json;
using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public static class AreaSeed
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static async Task ApplyAsync(string path, CatalogsDbContext db, IUtcClock clock, CancellationToken cancellationToken)
    {
        var entries = await LoadAsync(path, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var stored = await db.Areas.FromSqlRaw("SELECT * FROM [catalogs].[Areas] WITH (UPDLOCK)")
            .ToDictionaryAsync(area => area.Id, cancellationToken);
        var storedByName = stored.Values.ToDictionary(area => area.Name.Trim(), Names);
        var renames = new List<(Area Area, string Name)>();
        var inserts = new List<Area>();
        var now = clock.UtcNow;
        foreach (var (id, name) in entries)
        {
            if (stored.TryGetValue(id, out var area))
            {
                if (area.Name != name)
                    renames.Add((area, name));
            }
            else if (!storedByName.ContainsKey(name))
                inserts.Add(new Area { Id = id, Name = name, CreatedAt = now, UpdatedAt = now });
        }

        var renamedIds = renames.Select(rename => rename.Area.Id).ToHashSet();
        foreach (var (_, name) in renames)
        {
            if (storedByName.TryGetValue(name, out var owner) && !renamedIds.Contains(owner.Id))
                throw Invalid(path, $"name '{name}' is already used by area '{owner.Id}'.");
        }

        // Release names before assigning new ones, including when two entries swap names.
        if (renames.Any(rename => storedByName.TryGetValue(rename.Name, out var owner) && owner.Id != rename.Area.Id))
        {
            foreach (var (area, _) in renames)
                area.Name = $"~{area.Id:N}~";
            await db.SaveChangesAsync(cancellationToken);
        }

        foreach (var (area, name) in renames)
        {
            area.Name = name;
            area.UpdatedAt = now;
        }
        db.Areas.AddRange(inserts);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<List<(Guid Id, string Name)>> LoadAsync(string path, CancellationToken cancellationToken)
    {
        SeedEntry?[]? entries;
        try
        {
            await using var file = File.OpenRead(path);
            entries = await JsonSerializer.DeserializeAsync<SeedEntry?[]>(file, Json, cancellationToken);
        }
        catch (JsonException error)
        {
            throw Invalid(path, $"invalid JSON at '{error.Path ?? "$"}'.", error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Invalid(path, "the file could not be read.", error);
        }

        if (entries is null)
            throw Invalid(path, "expected a list of entries.");
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(Names);
        var result = new List<(Guid, string)>(entries.Length);
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            var name = entry?.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > Area.MaxNameLength)
                throw Invalid(path, $"entry {index + 1} has a blank or overlong name.");
            if (entry?.Id is not { Version: 7 } id || !ids.Add(id))
                throw Invalid(path, $"entry {index + 1} ('{name}') has an invalid or duplicate GUID v7.");
            if (!names.Add(name))
                throw Invalid(path, $"duplicate area name '{name}' in entry {index + 1}.");
            result.Add((id, name));
        }
        return result;
    }

    private static InvalidOperationException Invalid(string path, string message, Exception? inner = null) =>
        new($"Invalid area seed file '{path}' (Areas:SeedFile): {message}", inner);

    private sealed record SeedEntry(Guid Id, string? Name);
}

using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HikCentralMock;

internal sealed class MockStore : IDisposable
{
    private readonly SqliteConnection _database;
    private readonly object _gate = new();

    public MockStore(string path)
    {
        _database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _database.Open();
        using var command = Command("""
            CREATE TABLE IF NOT EXISTS levels (id INTEGER PRIMARY KEY, type INTEGER NOT NULL, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS reservations (id TEXT PRIMARY KEY NOT NULL, visitor_id TEXT UNIQUE NOT NULL,
                data TEXT NOT NULL, qr TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS seed_state (initialized INTEGER PRIMARY KEY);
            """);
        command.ExecuteNonQuery();
        using var initialized = Command("SELECT 1 FROM seed_state LIMIT 1");
        if (initialized.ExecuteScalar() is null)
            Reset("default");
    }

    public void Reset(string seed)
    {
        var seedPath = Path.Combine(AppContext.BaseDirectory, "Seeds", seed + ".json");
        var levels = JsonSerializer.Deserialize<SeedLevel[]>(File.ReadAllText(seedPath), Wire.JsonOptions)!;

        lock (_gate)
        {
            using var transaction = _database.BeginTransaction();
            using var clear = Command("DELETE FROM reservations; DELETE FROM levels; INSERT OR IGNORE INTO seed_state VALUES (1);");
            clear.Transaction = transaction;
            clear.ExecuteNonQuery();
            foreach (var level in levels)
            {
                using var insert = Command("INSERT INTO levels VALUES ($id, $type, $data)",
                    ("$id", level.Id), ("$type", level.Type), ("$data", JsonSerializer.Serialize(level, Wire.JsonOptions)));
                insert.Transaction = transaction;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public SeedLevel[] AccessLevels(int type)
    {
        lock (_gate)
            return ReadLevels(type);
    }

    private SeedLevel[] ReadLevels(int type)
    {
        using var command = Command("SELECT data FROM levels WHERE type = $type ORDER BY id", ("$type", type));
        using var reader = command.ExecuteReader();
        var items = new List<SeedLevel>();
        while (reader.Read())
            items.Add(JsonSerializer.Deserialize<SeedLevel>(reader.GetString(0), Wire.JsonOptions)!);
        return items.ToArray();
    }

    public void Add(Reservation reservation, long[] levelIds, string qr)
    {
        lock (_gate)
        {
            var visitorLevels = ReadLevels(2).ToDictionary(level => level.Id);
            var levels = levelIds.Select(id => visitorLevels.TryGetValue(id, out var level)
                ? new AccessEntry(new AccessLevelRef(id, new LevelBaseInfo(level.Name))) : throw Wire.NotFound()).ToArray();
            reservation = reservation with { AccessInfo = reservation.AccessInfo with { AccessLevelList = levels } };
            using var command = Command("INSERT INTO reservations VALUES ($id, $visitor, $data, $qr)",
                ("$id", reservation.AppointId), ("$visitor", reservation.VisitorInfo.VisitorId),
                ("$data", JsonSerializer.Serialize(reservation, Wire.JsonOptions)), ("$qr", qr));
            command.ExecuteNonQuery();
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            using var command = Command("DELETE FROM reservations WHERE id = $id", ("$id", id));
            return command.ExecuteNonQuery() != 0;
        }
    }

    public Reservation[] Reservations()
    {
        lock (_gate)
        {
            using var command = Command("SELECT data FROM reservations ORDER BY rowid");
            using var reader = command.ExecuteReader();
            var items = new List<Reservation>();
            while (reader.Read())
                items.Add(JsonSerializer.Deserialize<Reservation>(reader.GetString(0), Wire.JsonOptions)!);
            return items.ToArray();
        }
    }

    public (Reservation Reservation, string Qr)? FindVisitor(string visitorId)
    {
        lock (_gate)
        {
            using var command = Command("SELECT data, qr FROM reservations WHERE visitor_id = $id", ("$id", visitorId));
            using var reader = command.ExecuteReader();
            return reader.Read()
                ? (JsonSerializer.Deserialize<Reservation>(reader.GetString(0), Wire.JsonOptions)!, reader.GetString(1))
                : null;
        }
    }

    private SqliteCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = _database.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    public void Dispose() => _database.Dispose();
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Microsoft.Data.Sqlite;

namespace BodyCount;

public sealed record PlayerLeaderboardRow(
    ulong PlayerId,
    string Name,
    string HomeWorld,
    int EncounterCount,
    int UniqueZonesCount,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    string LastJob,
    uint LastTerritoryId,
    bool IsFavorite,
    string Note
);

public sealed record EncounterFeedRow(
    long Id,
    ulong PlayerId,
    string Name,
    string HomeWorld,
    string ClassJob,
    float Distance,
    Vector3 Position,
    uint TerritoryId,
    DateTime TimestampUtc
);

public sealed record CategoryStatRow(string Key, uint NumericKey, int Count);

public sealed class EncounterDatabase : IDisposable
{
    private readonly string _connectionString;
    private readonly object _dbLock = new();

    public EncounterDatabase()
    {
        var dbPath = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "encounters.db");
        Directory.CreateDirectory(Plugin.PluginInterface.ConfigDirectory.FullName);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        Initialize();
    }

    private void Initialize()
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;

                CREATE TABLE IF NOT EXISTS encounters (
                    id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    player_id     INTEGER NOT NULL,
                    player_name   TEXT    NOT NULL,
                    home_world    TEXT    NOT NULL,
                    class_job     TEXT    NOT NULL DEFAULT 'Unknown',
                    distance      REAL    NOT NULL,
                    pos_x         REAL    NOT NULL DEFAULT 0,
                    pos_y         REAL    NOT NULL DEFAULT 0,
                    pos_z         REAL    NOT NULL DEFAULT 0,
                    territory_id  INTEGER NOT NULL,
                    timestamp_utc INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS player_meta (
                    player_key  TEXT PRIMARY KEY,
                    is_favorite INTEGER NOT NULL DEFAULT 0,
                    note        TEXT    NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS idx_encounters_player_id ON encounters(player_id);
                CREATE INDEX IF NOT EXISTS idx_encounters_player_name ON encounters(player_name);
                CREATE INDEX IF NOT EXISTS idx_encounters_timestamp ON encounters(timestamp_utc);
                """;
            cmd.ExecuteNonQuery();

            EnsureColumn(conn, "encounters", "class_job", "TEXT NOT NULL DEFAULT 'Unknown'");
            EnsureColumn(conn, "encounters", "pos_x", "REAL NOT NULL DEFAULT 0");
            EnsureColumn(conn, "encounters", "pos_y", "REAL NOT NULL DEFAULT 0");
            EnsureColumn(conn, "encounters", "pos_z", "REAL NOT NULL DEFAULT 0");
        }
    }

    private static void EnsureColumn(SqliteConnection conn, string table, string column, string definition)
    {
        using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = pragmaCmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }

        using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alterCmd.ExecuteNonQuery();
    }

    private static string BuildPlayerKey(ulong playerId, string name, string world)
        => playerId != 0 ? playerId.ToString() : $"{name}@{world}";

    public void InsertEncounters(IEnumerable<PlayerEncounter> encounters)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO encounters (player_id, player_name, home_world, class_job, distance, pos_x, pos_y, pos_z, territory_id, timestamp_utc)
                VALUES ($pid, $name, $world, $job, $dist, $px, $py, $pz, $tid, $ts);
                """;

            var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pWorld = cmd.Parameters.Add("$world", SqliteType.Text);
            var pJob = cmd.Parameters.Add("$job", SqliteType.Text);
            var pDist = cmd.Parameters.Add("$dist", SqliteType.Real);
            var pPx = cmd.Parameters.Add("$px", SqliteType.Real);
            var pPy = cmd.Parameters.Add("$py", SqliteType.Real);
            var pPz = cmd.Parameters.Add("$pz", SqliteType.Real);
            var pTid = cmd.Parameters.Add("$tid", SqliteType.Integer);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Integer);

            foreach (var e in encounters)
            {
                pPid.Value = unchecked((long)e.PlayerId);
                pName.Value = e.Name;
                pWorld.Value = e.HomeWorld;
                pJob.Value = e.ClassJob;
                pDist.Value = e.Distance;
                pPx.Value = e.Position.X;
                pPy.Value = e.Position.Y;
                pPz.Value = e.Position.Z;
                pTid.Value = e.TerritoryId;
                pTs.Value = new DateTimeOffset(e.TimestampUtc, TimeSpan.Zero).ToUnixTimeSeconds();
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public DateTime? LastEncounterTimestamp(ulong playerId)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT timestamp_utc
                FROM encounters
                WHERE player_id = $pid
                ORDER BY timestamp_utc DESC, id DESC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$pid", unchecked((long)playerId));

            var result = cmd.ExecuteScalar();
            if (result == null || result == DBNull.Value)
                return null;

            return DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(result)).UtcDateTime;
        }
    }

    public (int TotalEncounters, int UniquePlayers, int TodayEncounters, int RepeatPlayers) GetGlobalStats()
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            var todayStart = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).ToUnixTimeSeconds();
            cmd.CommandText = $"""
                SELECT
                    COUNT(*),
                    COUNT(DISTINCT CASE WHEN player_id != 0 THEN CAST(player_id AS TEXT) ELSE player_name || '@' || home_world END),
                    SUM(CASE WHEN timestamp_utc >= {todayStart} THEN 1 ELSE 0 END),
                    (
                        SELECT COUNT(*) FROM (
                            SELECT 1 FROM encounters
                            GROUP BY CASE WHEN player_id != 0 THEN CAST(player_id AS TEXT) ELSE player_name || '@' || home_world END
                            HAVING COUNT(*) >= 2
                        )
                    )
                FROM encounters;
                """;

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return (0, 0, 0, 0);

            return (
                reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                reader.IsDBNull(3) ? 0 : reader.GetInt32(3)
            );
        }
    }

    public (bool IsFavorite, string Note, int EncounterCount) GetPlayerMetaAndCount(ulong playerId, string name, string world)
    {
        var key = BuildPlayerKey(playerId, name, world);
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            bool fav = false;
            string note = string.Empty;

            using (var metaCmd = conn.CreateCommand())
            {
                metaCmd.CommandText = "SELECT is_favorite, note FROM player_meta WHERE player_key = $key LIMIT 1;";
                metaCmd.Parameters.AddWithValue("$key", key);
                using var r = metaCmd.ExecuteReader();
                if (r.Read())
                {
                    fav = r.GetInt32(0) != 0;
                    note = r.GetString(1);
                }
            }

            int count;
            using (var cntCmd = conn.CreateCommand())
            {
                cntCmd.CommandText = playerId != 0
                    ? "SELECT COUNT(*) FROM encounters WHERE player_id = $pid;"
                    : "SELECT COUNT(*) FROM encounters WHERE player_name = $name AND home_world = $world;";
                cntCmd.Parameters.AddWithValue("$pid", unchecked((long)playerId));
                cntCmd.Parameters.AddWithValue("$name", name);
                cntCmd.Parameters.AddWithValue("$world", world);
                count = Convert.ToInt32(cntCmd.ExecuteScalar() ?? 0);
            }

            return (fav, note, count);
        }
    }

    public void SetPlayerMeta(ulong playerId, string name, string world, bool isFavorite, string note)
    {
        var key = BuildPlayerKey(playerId, name, world);
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO player_meta (player_key, is_favorite, note)
                VALUES ($key, $fav, $note)
                ON CONFLICT(player_key) DO UPDATE SET
                    is_favorite = excluded.is_favorite,
                    note = excluded.note;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$note", note ?? string.Empty);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeletePlayerHistory(ulong playerId, string name, string world)
    {
        var key = BuildPlayerKey(playerId, name, world);
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = playerId != 0
                    ? "DELETE FROM encounters WHERE player_id = $pid;"
                    : "DELETE FROM encounters WHERE player_name = $name AND home_world = $world;";
                cmd.Parameters.AddWithValue("$pid", unchecked((long)playerId));
                cmd.Parameters.AddWithValue("$name", name);
                cmd.Parameters.AddWithValue("$world", world);
                cmd.ExecuteNonQuery();
            }

            using (var metaCmd = conn.CreateCommand())
            {
                metaCmd.Transaction = tx;
                metaCmd.CommandText = "DELETE FROM player_meta WHERE player_key = $key;";
                metaCmd.Parameters.AddWithValue("$key", key);
                metaCmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<PlayerLeaderboardRow> GetAllPlayerSummaries()
    {
        var list = new List<PlayerLeaderboardRow>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                WITH grouped AS (
                    SELECT
                        CASE WHEN player_id != 0 THEN CAST(player_id AS TEXT) ELSE player_name || '@' || home_world END AS pkey,
                        MAX(player_id) AS pid,
                        MAX(player_name) AS pname,
                        MAX(home_world) AS hworld,
                        COUNT(*) AS cnt,
                        COUNT(DISTINCT territory_id) AS zcnt,
                        MIN(timestamp_utc) AS first_seen,
                        MAX(timestamp_utc) AS last_seen
                    FROM encounters
                    GROUP BY pkey
                )
                SELECT
                    g.pid,
                    g.pname,
                    g.hworld,
                    g.cnt,
                    g.zcnt,
                    g.first_seen,
                    g.last_seen,
                    COALESCE((
                        SELECT e2.class_job FROM encounters e2
                        WHERE (g.pid != 0 AND e2.player_id = g.pid) OR (g.pid = 0 AND e2.player_name = g.pname AND e2.home_world = g.hworld)
                        ORDER BY e2.timestamp_utc DESC, e2.id DESC LIMIT 1
                    ), 'Unknown'),
                    COALESCE((
                        SELECT e3.territory_id FROM encounters e3
                        WHERE (g.pid != 0 AND e3.player_id = g.pid) OR (g.pid = 0 AND e3.player_name = g.pname AND e3.home_world = g.hworld)
                        ORDER BY e3.timestamp_utc DESC, e3.id DESC LIMIT 1
                    ), 0),
                    COALESCE(m.is_favorite, 0),
                    COALESCE(m.note, '')
                FROM grouped g
                LEFT JOIN player_meta m ON m.player_key = g.pkey
                ORDER BY g.cnt DESC, g.last_seen DESC;
                """;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new PlayerLeaderboardRow(
                    PlayerId: unchecked((ulong)reader.GetInt64(0)),
                    Name: reader.GetString(1),
                    HomeWorld: reader.GetString(2),
                    EncounterCount: reader.GetInt32(3),
                    UniqueZonesCount: reader.GetInt32(4),
                    FirstSeenUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)).UtcDateTime,
                    LastSeenUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(6)).UtcDateTime,
                    LastJob: reader.GetString(7),
                    LastTerritoryId: (uint)reader.GetInt64(8),
                    IsFavorite: reader.GetInt32(9) != 0,
                    Note: reader.GetString(10)
                ));
            }
        }
        return list;
    }

    public List<EncounterFeedRow> GetRecentEncounters(int limit = 1000)
    {
        var list = new List<EncounterFeedRow>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, player_id, player_name, home_world, class_job, distance, pos_x, pos_y, pos_z, territory_id, timestamp_utc
                FROM encounters
                ORDER BY timestamp_utc DESC, id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new EncounterFeedRow(
                    Id: reader.GetInt64(0),
                    PlayerId: unchecked((ulong)reader.GetInt64(1)),
                    Name: reader.GetString(2),
                    HomeWorld: reader.GetString(3),
                    ClassJob: reader.GetString(4),
                    Distance: reader.GetFloat(5),
                    Position: new Vector3(reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)),
                    TerritoryId: (uint)reader.GetInt64(9),
                    TimestampUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(10)).UtcDateTime
                ));
            }
        }
        return list;
    }

    public List<EncounterFeedRow> GetPlayerHistory(ulong playerId, string name, string world)
    {
        var list = new List<EncounterFeedRow>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = playerId != 0
                ? """
                  SELECT id, player_id, player_name, home_world, class_job, distance, pos_x, pos_y, pos_z, territory_id, timestamp_utc
                  FROM encounters
                  WHERE player_id = $pid
                  ORDER BY timestamp_utc DESC, id DESC;
                  """
                : """
                  SELECT id, player_id, player_name, home_world, class_job, distance, pos_x, pos_y, pos_z, territory_id, timestamp_utc
                  FROM encounters
                  WHERE player_name = $name AND home_world = $world
                  ORDER BY timestamp_utc DESC, id DESC;
                  """;
            cmd.Parameters.AddWithValue("$pid", unchecked((long)playerId));
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$world", world);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new EncounterFeedRow(
                    Id: reader.GetInt64(0),
                    PlayerId: unchecked((ulong)reader.GetInt64(1)),
                    Name: reader.GetString(2),
                    HomeWorld: reader.GetString(3),
                    ClassJob: reader.GetString(4),
                    Distance: reader.GetFloat(5),
                    Position: new Vector3(reader.GetFloat(6), reader.GetFloat(7), reader.GetFloat(8)),
                    TerritoryId: (uint)reader.GetInt64(9),
                    TimestampUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(10)).UtcDateTime
                ));
            }
        }
        return list;
    }

    public (List<CategoryStatRow> TopZones, List<CategoryStatRow> TopWorlds, List<CategoryStatRow> TopJobs, int[] HourlyBuckets) GetAnalytics()
    {
        var zones = new List<CategoryStatRow>();
        var worlds = new List<CategoryStatRow>();
        var jobs = new List<CategoryStatRow>();
        var hours = new int[24];

        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT territory_id, COUNT(*) AS c
                    FROM encounters
                    GROUP BY territory_id
                    ORDER BY c DESC
                    LIMIT 10;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    zones.Add(new CategoryStatRow(string.Empty, (uint)r.GetInt64(0), r.GetInt32(1)));
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT home_world, COUNT(*) AS c
                    FROM encounters
                    GROUP BY home_world
                    ORDER BY c DESC
                    LIMIT 10;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    worlds.Add(new CategoryStatRow(r.GetString(0), 0, r.GetInt32(1)));
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT class_job, COUNT(*) AS c
                    FROM encounters
                    GROUP BY class_job
                    ORDER BY c DESC
                    LIMIT 10;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    jobs.Add(new CategoryStatRow(r.GetString(0), 0, r.GetInt32(1)));
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT timestamp_utc FROM encounters;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var localHour = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(0)).ToLocalTime().Hour;
                    hours[localHour]++;
                }
            }
        }

        return (zones, worlds, jobs, hours);
    }

    public void Dispose() { }
}

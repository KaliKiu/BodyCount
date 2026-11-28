using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace BodyCount;

public sealed record PlayerSummary(
    ulong PlayerId,
    string Name,
    string HomeWorld,
    int EncounterCount,
    DateTime LastSeenUtc
);

public sealed class EncounterDatabase : IDisposable
{
    private readonly string _connectionString;
    private readonly object _dbLock = new();

    public EncounterDatabase()
    {
        SQLitePCL.Batteries_V2.Init();

        var configDir = Plugin.PluginInterface.ConfigDirectory.FullName;
        Directory.CreateDirectory(configDir);

        var dbPath = Path.Combine(configDir, "encounters.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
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
                territory_id  INTEGER NOT NULL,
                timestamp_utc INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_encounters_player_id ON encounters(player_id);
            CREATE INDEX IF NOT EXISTS idx_encounters_player_name ON encounters(player_name);
            CREATE INDEX IF NOT EXISTS idx_encounters_timestamp ON encounters(timestamp_utc);
            """;
            cmd.ExecuteNonQuery();

            // Migrate older encounters.db files that were created before class_job existed
            using var pragmaCmd = conn.CreateCommand();
            pragmaCmd.CommandText = "PRAGMA table_info(encounters);";
            bool hasClassJob = false;
            using (var reader = pragmaCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (string.Equals(reader.GetString(1), "class_job", StringComparison.OrdinalIgnoreCase))
                    {
                        hasClassJob = true;
                        break;
                    }
                }
            }

            if (!hasClassJob)
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = "ALTER TABLE encounters ADD COLUMN class_job TEXT NOT NULL DEFAULT 'Unknown';";
                alterCmd.ExecuteNonQuery();
            }
        }
    }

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
            INSERT INTO encounters (player_id, player_name, home_world, class_job, distance, territory_id, timestamp_utc)
            VALUES ($pid, $name, $world, $job, $dist, $tid, $ts);
            """;

            var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pWorld = cmd.Parameters.Add("$world", SqliteType.Text);
            var pJob = cmd.Parameters.Add("$job", SqliteType.Text);
            var pDist = cmd.Parameters.Add("$dist", SqliteType.Real);
            var pTid = cmd.Parameters.Add("$tid", SqliteType.Integer);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Integer);

            foreach (var e in encounters)
            {
                pPid.Value = unchecked((long)e.PlayerId);
                pName.Value = e.Name;
                pWorld.Value = e.HomeWorld;
                pJob.Value = e.ClassJob;
                pDist.Value = e.Distance;
                pTid.Value = e.TerritoryId;
                pTs.Value = new DateTimeOffset(e.TimestampUtc, TimeSpan.Zero).ToUnixTimeSeconds();
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<PlayerSummary> GetLeaderboard(int limit = 100)
    {
        var list = new List<PlayerSummary>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT player_id,
                       MAX(player_name),
                       MAX(home_world),
                       COUNT(*) AS cnt,
                       MAX(timestamp_utc) AS last_seen
                FROM encounters
                GROUP BY CASE WHEN player_id != 0 THEN player_id ELSE player_name || '@' || home_world END
                ORDER BY cnt DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new PlayerSummary(
                    PlayerId: unchecked((ulong)reader.GetInt64(0)),
                    Name: reader.GetString(1),
                    HomeWorld: reader.GetString(2),
                    EncounterCount: reader.GetInt32(3),
                    LastSeenUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)).UtcDateTime
                ));
            }
        }
        return list;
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
                ORDER BY timestamp_utc DESC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$pid", unchecked((long)playerId));
            var result = cmd.ExecuteScalar();
            return result != null && result != DBNull.Value ? DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(result)).UtcDateTime : null;
        }
    }

    public (int TotalEncounters, int UniquePlayers, int TodayEncounters) GetGlobalStats()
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
                SUM(CASE WHEN timestamp_utc >= {todayStart} THEN 1 ELSE 0 END)
            FROM encounters;
            """;

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return (0, 0, 0);

            return (
                reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                reader.IsDBNull(2) ? 0 : reader.GetInt32(2)
            );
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
            SELECT
                MAX(player_id),
                MAX(player_name),
                MAX(home_world),
                COUNT(*) AS cnt,
                MIN(timestamp_utc) AS first_seen,
                MAX(timestamp_utc) AS last_seen,
                COALESCE((
                    SELECT class_job FROM encounters e2
                    WHERE e2.player_id = encounters.player_id
                    ORDER BY e2.timestamp_utc DESC, e2.id DESC LIMIT 1
                ), 'Unknown') AS last_job,
                COALESCE((
                    SELECT territory_id FROM encounters e3
                    WHERE e3.player_id = encounters.player_id
                    ORDER BY e3.timestamp_utc DESC, e3.id DESC LIMIT 1
                ), 0) AS last_tid,
                AVG(distance) AS avg_dist
            FROM encounters
            GROUP BY CASE WHEN player_id != 0 THEN CAST(player_id AS TEXT) ELSE player_name || '@' || home_world END
            ORDER BY cnt DESC, last_seen DESC;
            """;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new PlayerLeaderboardRow(
                    PlayerId: unchecked((ulong)reader.GetInt64(0)),
                    Name: reader.GetString(1),
                    HomeWorld: reader.GetString(2),
                    EncounterCount: reader.GetInt32(3),
                    FirstSeenUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)).UtcDateTime,
                    LastSeenUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)).UtcDateTime,
                    LastJob: reader.GetString(6),
                    LastTerritoryId: (uint)reader.GetInt64(7),
                    AvgDistance: reader.GetFloat(8)
                ));
            }
        }
        return list;
    }

    public List<EncounterFeedRow> GetRecentEncounters(int limit = 500)
    {
        var list = new List<EncounterFeedRow>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
            SELECT id, player_id, player_name, home_world, class_job, distance, territory_id, timestamp_utc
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
                    TerritoryId: (uint)reader.GetInt64(6),
                    TimestampUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(7)).UtcDateTime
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
              SELECT id, player_id, player_name, home_world, class_job, distance, territory_id, timestamp_utc
              FROM encounters
              WHERE player_id = $pid
              ORDER BY timestamp_utc DESC, id DESC;
              """
                : """
              SELECT id, player_id, player_name, home_world, class_job, distance, territory_id, timestamp_utc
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
                    TerritoryId: (uint)reader.GetInt64(6),
                    TimestampUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(7)).UtcDateTime
                ));
            }
        }
        return list;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }
}

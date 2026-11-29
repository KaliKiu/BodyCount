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
    string FcTag,
    int EncounterCount,
    long TotalDurationSec,
    int UniqueZonesCount,
    int PartyEncountersCount,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    string LastJob,
    string LastStatus,
    uint LastTerritoryId,
    bool IsFavorite,
    string Note
);

public sealed record EncounterFeedRow(
    long Id,
    ulong PlayerId,
    string Name,
    string HomeWorld,
    string CurrentWorld,
    string FcTag,
    string ClassJob,
    string OnlineStatus,
    bool IsPartyMember,
    bool IsInCombat,
    float Distance,
    Vector3 Position,
    uint TerritoryId,
    int DurationSec,
    DateTime TimestampUtc
);

public sealed record CategoryStatRow(string Key, uint NumericKey, int Count);

public sealed record LatestPlayerDbState(
    long RowId,
    DateTime TimestampUtc,
    int DurationSec,
    uint TerritoryId
);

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
                PRAGMA synchronous = NORMAL;

                CREATE TABLE IF NOT EXISTS encounters (
                    id              INTEGER PRIMARY KEY AUTOINCREMENT,
                    player_id       INTEGER NOT NULL,
                    player_name     TEXT    NOT NULL,
                    home_world      TEXT    NOT NULL,
                    current_world   TEXT    NOT NULL DEFAULT 'Unknown',
                    fc_tag          TEXT    NOT NULL DEFAULT '',
                    class_job       TEXT    NOT NULL DEFAULT 'Unknown',
                    online_status   TEXT    NOT NULL DEFAULT 'None',
                    is_party_member INTEGER NOT NULL DEFAULT 0,
                    is_in_combat    INTEGER NOT NULL DEFAULT 0,
                    distance        REAL    NOT NULL,
                    pos_x           REAL    NOT NULL DEFAULT 0,
                    pos_y           REAL    NOT NULL DEFAULT 0,
                    pos_z           REAL    NOT NULL DEFAULT 0,
                    territory_id    INTEGER NOT NULL,
                    duration_sec    INTEGER NOT NULL DEFAULT 0,
                    timestamp_utc   INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS player_meta (
                    player_key  TEXT PRIMARY KEY,
                    is_favorite INTEGER NOT NULL DEFAULT 0,
                    note        TEXT    NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS idx_encounters_player_id ON encounters(player_id);
                CREATE INDEX IF NOT EXISTS idx_encounters_player_name ON encounters(player_name, home_world);
                CREATE INDEX IF NOT EXISTS idx_encounters_timestamp ON encounters(timestamp_utc);
                CREATE INDEX IF NOT EXISTS idx_encounters_territory_ts ON encounters(territory_id, timestamp_utc);
                """;
            cmd.ExecuteNonQuery();

            EnsureColumn(conn, "encounters", "current_world", "TEXT NOT NULL DEFAULT 'Unknown'");
            EnsureColumn(conn, "encounters", "fc_tag", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(conn, "encounters", "class_job", "TEXT NOT NULL DEFAULT 'Unknown'");
            EnsureColumn(conn, "encounters", "online_status", "TEXT NOT NULL DEFAULT 'None'");
            EnsureColumn(conn, "encounters", "is_party_member", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, "encounters", "is_in_combat", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, "encounters", "pos_x", "REAL NOT NULL DEFAULT 0");
            EnsureColumn(conn, "encounters", "pos_y", "REAL NOT NULL DEFAULT 0");
            EnsureColumn(conn, "encounters", "pos_z", "REAL NOT NULL DEFAULT 0");
            EnsureColumn(conn, "encounters", "duration_sec", "INTEGER NOT NULL DEFAULT 0");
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

    public static string BuildPlayerKey(string name, string world)
        => $"{name.Trim().ToLowerInvariant()}@{world.Trim().ToLowerInvariant()}";

    public Dictionary<string, LatestPlayerDbState> LoadAllLatestStates()
    {
        var map = new Dictionary<string, LatestPlayerDbState>(StringComparer.OrdinalIgnoreCase);
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                WITH ranked AS (
                    SELECT
                        id,
                        LOWER(TRIM(player_name)) || '@' || LOWER(TRIM(home_world)) AS pkey,
                        timestamp_utc,
                        duration_sec,
                        territory_id,
                        ROW_NUMBER() OVER (
                            PARTITION BY LOWER(TRIM(player_name)) || '@' || LOWER(TRIM(home_world))
                            ORDER BY timestamp_utc DESC, id DESC
                        ) AS rn
                    FROM encounters
                )
                SELECT pkey, id, timestamp_utc, duration_sec, territory_id
                FROM ranked
                WHERE rn = 1;
                """;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                map[key] = new LatestPlayerDbState(
                    RowId: reader.GetInt64(1),
                    TimestampUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)).UtcDateTime,
                    DurationSec: reader.GetInt32(3),
                    TerritoryId: (uint)reader.GetInt64(4)
                );
            }
        }
        return map;
    }

    public (Dictionary<string, int> Counts, HashSet<string> Favorites) LoadNameplateCaches()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var favorites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT LOWER(TRIM(player_name)) || '@' || LOWER(TRIM(home_world)) AS pkey, COUNT(*)
                    FROM encounters
                    GROUP BY pkey;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    counts[r.GetString(0)] = r.GetInt32(1);
            }

            using (var favCmd = conn.CreateCommand())
            {
                favCmd.CommandText = "SELECT player_key FROM player_meta WHERE is_favorite = 1;";
                using var r = favCmd.ExecuteReader();
                while (r.Read())
                    favorites.Add(r.GetString(0));
            }
        }

        return (counts, favorites);
    }

    public List<(string PlayerKey, long RowId)> InsertEncounters(IEnumerable<PlayerEncounter> encounters)
    {
        var inserted = new List<(string, long)>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO encounters (
                    player_id, player_name, home_world, current_world, fc_tag,
                    class_job, online_status, is_party_member, is_in_combat,
                    distance, pos_x, pos_y, pos_z, territory_id, duration_sec, timestamp_utc
                )
                VALUES (
                    $pid, $name,$hworld, $cworld,$fc,
                    $job,$status, $party,$combat,
                    $dist,$px, $py,$pz, $tid, 0,$ts
                );
                SELECT last_insert_rowid();
                """;

            var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pHWorld = cmd.Parameters.Add("$hworld", SqliteType.Text);
            var pCWorld = cmd.Parameters.Add("$cworld", SqliteType.Text);
            var pFc = cmd.Parameters.Add("$fc", SqliteType.Text);
            var pJob = cmd.Parameters.Add("$job", SqliteType.Text);
            var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
            var pParty = cmd.Parameters.Add("$party", SqliteType.Integer);
            var pCombat = cmd.Parameters.Add("$combat", SqliteType.Integer);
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
                pHWorld.Value = e.HomeWorld;
                pCWorld.Value = e.CurrentWorld;
                pFc.Value = e.FcTag;
                pJob.Value = e.ClassJob;
                pStatus.Value = e.OnlineStatus;
                pParty.Value = e.IsPartyMember ? 1 : 0;
                pCombat.Value = e.IsInCombat ? 1 : 0;
                pDist.Value = e.Distance;
                pPx.Value = e.Position.X;
                pPy.Value = e.Position.Y;
                pPz.Value = e.Position.Z;
                pTid.Value = e.TerritoryId;
                pTs.Value = new DateTimeOffset(e.TimestampUtc, TimeSpan.Zero).ToUnixTimeSeconds();

                long rowId = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
                inserted.Add((BuildPlayerKey(e.Name, e.HomeWorld), rowId));
            }

            tx.Commit();
        }
        return inserted;
    }

    public void UpdateEncounterDuration(long rowId, int durationSec)
    {
        if (rowId <= 0)
            return;

        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE encounters SET duration_sec = MAX(duration_sec, $dur) WHERE id =$id;";
            cmd.Parameters.AddWithValue("$dur", Math.Max(0, durationSec));
            cmd.Parameters.AddWithValue("$id", rowId);
            cmd.ExecuteNonQuery();
        }
    }

    public (int TotalEncounters, int UniquePlayers, int TodayEncounters, int RepeatPlayers, long TotalDurationSec) GetGlobalStats()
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
                    COUNT(DISTINCT LOWER(TRIM(player_name)) || '@' || LOWER(TRIM(home_world))),
                    SUM(CASE WHEN timestamp_utc >= {todayStart} THEN 1 ELSE 0 END),
                    (
                        SELECT COUNT(*) FROM (
                            SELECT 1 FROM encounters
                            GROUP BY LOWER(TRIM(player_name)) || '@' || LOWER(TRIM(home_world))
                            HAVING COUNT(*) >= 2
                        )
                    ),
                    COALESCE(SUM(duration_sec), 0)
                FROM encounters;
                """;

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return (0, 0, 0, 0, 0);

            return (
                reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                reader.IsDBNull(4) ? 0 : reader.GetInt64(4)
            );
        }
    }

    public (bool IsFavorite, string Note, int EncounterCount) GetPlayerMetaAndCount(string name, string world)
    {
        var key = BuildPlayerKey(name, world);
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
                cntCmd.CommandText = """
                    SELECT COUNT(*) FROM encounters
                    WHERE LOWER(TRIM(player_name)) = LOWER(TRIM($name))
                      AND LOWER(TRIM(home_world)) = LOWER(TRIM($world));
                    """;
                cntCmd.Parameters.AddWithValue("$name", name);
                cntCmd.Parameters.AddWithValue("$world", world);
                count = Convert.ToInt32(cntCmd.ExecuteScalar() ?? 0);
            }

            return (fav, note, count);
        }
    }

    public void SetPlayerMeta(string name, string world, bool isFavorite, string note)
    {
        var key = BuildPlayerKey(name, world);
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO player_meta (player_key, is_favorite, note)
                VALUES ($key,$fav, $note)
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

    public void DeletePlayerHistory(string name, string world)
    {
        var key = BuildPlayerKey(name, world);
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM encounters
                    WHERE LOWER(TRIM(player_name)) = LOWER(TRIM($name))
                      AND LOWER(TRIM(home_world)) = LOWER(TRIM($world));
                    """;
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

    public void ResetAllData()
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM encounters;
                DELETE FROM player_meta;
                DELETE FROM sqlite_sequence WHERE name = 'encounters';
                VACUUM;
                """;
            cmd.ExecuteNonQuery();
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
                WITH ranked AS (
                    SELECT
                        LOWER(TRIM(player_name)) || '@' || LOWER(TRIM(home_world)) AS pkey,
                        player_id,
                        player_name,
                        home_world,
                        fc_tag,
                        class_job,
                        online_status,
                        is_party_member,
                        territory_id,
                        duration_sec,
                        timestamp_utc,
                        ROW_NUMBER() OVER (
                            PARTITION BY LOWER(TRIM(player_name)) || '@' || LOWER(TRIM(home_world))
                            ORDER BY timestamp_utc DESC, id DESC
                        ) AS rn
                    FROM encounters
                ),
                grouped AS (
                    SELECT
                        pkey,
                        MAX(CASE WHEN rn = 1 THEN player_id END) AS pid,
                        MAX(CASE WHEN rn = 1 THEN player_name END) AS pname,
                        MAX(CASE WHEN rn = 1 THEN home_world END) AS hworld,
                        MAX(CASE WHEN rn = 1 THEN fc_tag END) AS last_fc,
                        COUNT(*) AS cnt,
                        COALESCE(SUM(duration_sec), 0) AS total_dur,
                        COUNT(DISTINCT territory_id) AS zcnt,
                        SUM(is_party_member) AS pcnt,
                        MIN(timestamp_utc) AS first_seen,
                        MAX(timestamp_utc) AS last_seen,
                        MAX(CASE WHEN rn = 1 THEN class_job END) AS last_job,
                        MAX(CASE WHEN rn = 1 THEN online_status END) AS last_status,
                        MAX(CASE WHEN rn = 1 THEN territory_id END) AS last_tid
                    FROM ranked
                    GROUP BY pkey
                )
                SELECT
                    COALESCE(g.pid, 0),
                    COALESCE(g.pname, 'Unknown'),
                    COALESCE(g.hworld, 'Unknown'),
                    COALESCE(g.last_fc, ''),
                    g.cnt,
                    g.total_dur,
                    g.zcnt,
                    g.pcnt,
                    g.first_seen,
                    g.last_seen,
                    COALESCE(g.last_job, 'Unknown'),
                    COALESCE(g.last_status, 'None'),
                    COALESCE(g.last_tid, 0),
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
                    FcTag: reader.GetString(3),
                    EncounterCount: reader.GetInt32(4),
                    TotalDurationSec: reader.GetInt64(5),
                    UniqueZonesCount: reader.GetInt32(6),
                    PartyEncountersCount: reader.GetInt32(7),
                    FirstSeenUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(8)).UtcDateTime,
                    LastSeenUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(9)).UtcDateTime,
                    LastJob: reader.GetString(10),
                    LastStatus: reader.GetString(11),
                    LastTerritoryId: (uint)reader.GetInt64(12),
                    IsFavorite: reader.GetInt32(13) != 0,
                    Note: reader.GetString(14)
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
                SELECT id, player_id, player_name, home_world, current_world, fc_tag,
                       class_job, online_status, is_party_member, is_in_combat,
                       distance, pos_x, pos_y, pos_z, territory_id, duration_sec, timestamp_utc
                FROM encounters
                ORDER BY timestamp_utc DESC, id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(ReadFeedRow(reader));
        }
        return list;
    }

    public List<EncounterFeedRow> GetPlayerHistory(string name, string world)
    {
        var list = new List<EncounterFeedRow>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, player_id, player_name, home_world, current_world, fc_tag,
                       class_job, online_status, is_party_member, is_in_combat,
                       distance, pos_x, pos_y, pos_z, territory_id, duration_sec, timestamp_utc
                FROM encounters
                WHERE LOWER(TRIM(player_name)) = LOWER(TRIM($name))
                  AND LOWER(TRIM(home_world)) = LOWER(TRIM($world))
                ORDER BY timestamp_utc DESC, id DESC;
                """;
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$world", world);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(ReadFeedRow(reader));
        }
        return list;
    }

    public List<EncounterFeedRow> GetCoLocatedEncounters(uint territoryId, DateTime centerUtc, int windowMinutes, string excludeName, string excludeWorld)
    {
        var list = new List<EncounterFeedRow>();
        var utcCeneter = centerUtc.Kind == DateTimeKind.Utc ? centerUtc : centerUtc.ToUniversalTime();
        long centerUnix = new DateTimeOffset(centerUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        long halfWindowSec = Math.Max(30, windowMinutes * 60L);

        try
        {


            lock (_dbLock)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                SELECT id, player_id, player_name, home_world, current_world, fc_tag,
                       class_job, online_status, is_party_member, is_in_combat,
                       distance, pos_x, pos_y, pos_z, territory_id, duration_sec, timestamp_utc
                FROM encounters
                WHERE territory_id = $tid
                  AND timestamp_utc BETWEEN $minTs AND $maxTs
                  AND NOT (LOWER(TRIM(player_name)) = LOWER(TRIM($exName)) AND LOWER(TRIM(home_world)) = LOWER(TRIM($exWorld)))
                ORDER BY ABS(timestamp_utc - $centerTs) ASC, id DESC
                LIMIT 250;
                """;
                cmd.Parameters.AddWithValue("$tid", territoryId);
                cmd.Parameters.AddWithValue("$minTs", centerUnix - halfWindowSec);
                cmd.Parameters.AddWithValue("$maxTs", centerUnix + halfWindowSec);
                cmd.Parameters.AddWithValue("$centerTs", centerUnix);
                cmd.Parameters.AddWithValue("$exName", excludeName);
                cmd.Parameters.AddWithValue("$exWorld", excludeWorld);


                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add(ReadFeedRow(reader));
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error fetching co-located encounters");
        }
        return list;
    }

    private static EncounterFeedRow ReadFeedRow(SqliteDataReader reader)
    {
        return new EncounterFeedRow(
            Id: reader.GetInt64(0),
            PlayerId: unchecked((ulong)reader.GetInt64(1)),
            Name: reader.GetString(2),
            HomeWorld: reader.GetString(3),
            CurrentWorld: reader.GetString(4),
            FcTag: reader.GetString(5),
            ClassJob: reader.GetString(6),
            OnlineStatus: reader.GetString(7),
            IsPartyMember: reader.GetInt32(8) != 0,
            IsInCombat: reader.GetInt32(9) != 0,
            Distance: reader.GetFloat(10),
            Position: new Vector3(reader.GetFloat(11), reader.GetFloat(12), reader.GetFloat(13)),
            TerritoryId: (uint)reader.GetInt64(14),
            DurationSec: reader.GetInt32(15),
            TimestampUtc: DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(16)).UtcDateTime
        );
    }

    public (List<CategoryStatRow> TopZones, List<CategoryStatRow> TopWorlds, List<CategoryStatRow> TopFcs, List<CategoryStatRow> TopJobs, int[] HourlyBuckets) GetAnalytics()
    {
        var zones = new List<CategoryStatRow>();
        var worlds = new List<CategoryStatRow>();
        var fcs = new List<CategoryStatRow>();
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
                    SELECT fc_tag, COUNT(*) AS c
                    FROM encounters
                    WHERE fc_tag != ''
                    GROUP BY fc_tag
                    ORDER BY c DESC
                    LIMIT 10;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    fcs.Add(new CategoryStatRow(r.GetString(0), 0, r.GetInt32(1)));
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

        return (zones, worlds, fcs, jobs, hours);
    }

    public void Dispose() { }
}

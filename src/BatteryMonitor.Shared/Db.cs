using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BatteryMonitor.Shared;

/// <summary>Small key/value store (the meta table), as an interface so tests can fake it.</summary>
public interface IMetaStore
{
    string? GetMeta(string key);
    void SetMeta(string key, string? value);
}

/// <summary>
/// SQLite store for samples and events. Timestamps are stored as UTC ISO-8601 text
/// ("O" format), which is fixed width, so text comparison orders them correctly.
/// </summary>
public sealed class Db : IDisposable, IMetaStore, IRollupSource
{
    /// <summary>Raw sample rows older than this are purged.</summary>
    public const int RetentionDays = 14;

    /// <summary>Hourly rollups are kept this long.</summary>
    public const int RollupRetentionDays = 365;

    private static readonly HashSet<string> SampleTables = new(StringComparer.Ordinal)
    {
        "battery_samples", "process_samples", "power_events", "meta", "alerts", "rollup_hours", "rollup_apps", "health", "startup_changes", "sensor_samples", "volume_samples", "file_changes", "process_hours"
    };

    private readonly string _connectionString;

    /// <summary>Path of the SQLite file.</summary>
    public string FilePath { get; }

    public Db(string path)
    {
        FilePath = path;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        Initialise();
    }

    private void Initialise()
    {
        using var con = Open();
        using (var pragma = con.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL;";
            pragma.ExecuteScalar();
        }

        using var tx = con.BeginTransaction();
        Exec(con, tx, """
            CREATE TABLE IF NOT EXISTS battery_samples (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                utc           TEXT    NOT NULL,
                percent       INTEGER NOT NULL,
                on_ac         INTEGER NOT NULL,
                rate_mw       INTEGER NULL,
                remaining_mwh INTEGER NULL,
                full_mwh      INTEGER NULL,
                baseline_mwh  REAL    NULL
            );
            CREATE INDEX IF NOT EXISTS ix_battery_samples_utc ON battery_samples(utc);

            CREATE TABLE IF NOT EXISTS process_samples (
                id                INTEGER PRIMARY KEY AUTOINCREMENT,
                utc               TEXT    NOT NULL,
                pid               INTEGER NOT NULL,
                parent_pid        INTEGER NOT NULL,
                name              TEXT    NOT NULL,
                path              TEXT    NULL,
                cpu_percent       REAL    NOT NULL,
                cpu_ms_delta      INTEGER NOT NULL,
                working_set_bytes INTEGER NOT NULL,
                service_names     TEXT    NULL,
                energy_mwh        REAL    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_process_samples_utc ON process_samples(utc);

            CREATE TABLE IF NOT EXISTS power_events (
                id      INTEGER PRIMARY KEY AUTOINCREMENT,
                utc     TEXT    NOT NULL,
                kind    TEXT    NOT NULL,
                percent INTEGER NOT NULL,
                detail  TEXT    NULL
            );
            CREATE INDEX IF NOT EXISTS ix_power_events_utc ON power_events(utc);

            CREATE TABLE IF NOT EXISTS alerts (
                id   INTEGER PRIMARY KEY AUTOINCREMENT,
                utc  TEXT    NOT NULL,
                kind TEXT    NOT NULL,
                pid  INTEGER NOT NULL,
                name TEXT    NOT NULL,
                message TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_alerts_utc ON alerts(utc);

            CREATE TABLE IF NOT EXISTS meta (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS rollup_hours (
                hour_utc            TEXT PRIMARY KEY,
                how                 INTEGER NOT NULL,
                battery_minutes     REAL NOT NULL,
                ac_minutes          REAL NOT NULL,
                pct_drop_on_battery REAL NOT NULL,
                energy_mwh          REAL NOT NULL,
                pct_per_hour        REAL NULL,
                start_pct           INTEGER NOT NULL,
                end_pct             INTEGER NOT NULL,
                max_pct             INTEGER NOT NULL,
                min_pct             INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_rollup_hours_how ON rollup_hours(how);

            CREATE TABLE IF NOT EXISTS rollup_apps (
                hour_utc   TEXT NOT NULL,
                app        TEXT NOT NULL,
                energy_mwh REAL NOT NULL,
                PRIMARY KEY (hour_utc, app)
            );

            CREATE TABLE IF NOT EXISTS health (
                day        TEXT PRIMARY KEY,
                design_mwh INTEGER NOT NULL,
                full_mwh   INTEGER NOT NULL,
                cycles     INTEGER NULL
            );
            CREATE TABLE IF NOT EXISTS startup_changes (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                utc          TEXT NOT NULL,
                item_id      TEXT NOT NULL,
                name         TEXT NOT NULL,
                kind         TEXT NOT NULL,
                prev_state   TEXT NOT NULL,
                new_state    TEXT NOT NULL,
                undone_utc   TEXT NULL,
                per_day_mwh  REAL NULL
            );
            CREATE TABLE IF NOT EXISTS sensor_samples (
                utc        TEXT NOT NULL,
                cpu_temp_c REAL NULL,
                cpu_w      REAL NULL
            );
            CREATE INDEX IF NOT EXISTS ix_sensor_samples_utc ON sensor_samples(utc);
            CREATE TABLE IF NOT EXISTS volume_samples (
                utc   TEXT    NOT NULL,
                drive TEXT    NOT NULL,
                total INTEGER NOT NULL,
                free  INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_volume_samples_utc ON volume_samples(utc);
            CREATE TABLE IF NOT EXISTS file_changes (
                utc    TEXT    NOT NULL,
                drive  TEXT    NOT NULL,
                path   TEXT    NOT NULL,
                delta  INTEGER NOT NULL,
                size   INTEGER NULL,
                writes INTEGER NOT NULL,
                kind   TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_file_changes_utc ON file_changes(utc);
            CREATE TABLE IF NOT EXISTS process_hours (
                hour_utc      TEXT    NOT NULL,
                pid           INTEGER NOT NULL,
                name          TEXT    NOT NULL,
                path          TEXT    NULL,
                service_names TEXT    NULL,
                energy_mwh    REAL    NOT NULL,
                cpu_ms        INTEGER NOT NULL,
                first_utc     TEXT    NOT NULL,
                last_utc      TEXT    NOT NULL,
                chip_mwh      REAL    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_process_hours_hour ON process_hours(hour_utc);
            CREATE TABLE IF NOT EXISTS process_hours_done (hour_utc TEXT PRIMARY KEY);
            INSERT OR IGNORE INTO meta(key, value) VALUES ('schema_version', '6');
            UPDATE meta SET value = '6' WHERE key = 'schema_version' AND CAST(value AS INTEGER) < 6;
            """);
        // v5: estimated CPU chip energy per process (also on AC). v6: bytes read and written per process.
        var cols = new HashSet<string>(StringComparer.Ordinal);
        using (var info = con.CreateCommand())
        {
            info.Transaction = tx;
            info.CommandText = "PRAGMA table_info(process_samples);";
            using var r = info.ExecuteReader();
            while (r.Read()) cols.Add(r.GetString(1));
        }
        if (!cols.Contains("chip_mwh")) Exec(con, tx, "ALTER TABLE process_samples ADD COLUMN chip_mwh REAL NOT NULL DEFAULT 0;");
        if (!cols.Contains("read_bytes")) Exec(con, tx, "ALTER TABLE process_samples ADD COLUMN read_bytes INTEGER NOT NULL DEFAULT 0;");
        if (!cols.Contains("write_bytes")) Exec(con, tx, "ALTER TABLE process_samples ADD COLUMN write_bytes INTEGER NOT NULL DEFAULT 0;");
        tx.Commit();
    }

    public void InsertBattery(BatterySample s, double baselineMwh)
    {
        using var con = Open();
        using var tx = con.BeginTransaction();
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO battery_samples(utc, percent, on_ac, rate_mw, remaining_mwh, full_mwh, baseline_mwh)
            VALUES ($utc, $percent, $on_ac, $rate, $remaining, $full, $baseline);
            """;
        cmd.Parameters.AddWithValue("$utc", Iso(s.Utc));
        cmd.Parameters.AddWithValue("$percent", s.Percent);
        cmd.Parameters.AddWithValue("$on_ac", s.OnAc ? 1 : 0);
        cmd.Parameters.AddWithValue("$rate", NullIfNull(s.RateMw));
        cmd.Parameters.AddWithValue("$remaining", NullIfNull(s.RemainingMwh));
        cmd.Parameters.AddWithValue("$full", NullIfNull(s.FullMwh));
        cmd.Parameters.AddWithValue("$baseline", baselineMwh);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>Saves one CPU temperature / package power reading (either may be null).</summary>
    public void InsertSensor(DateTime utc, double? tempC, double? packageW)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "INSERT INTO sensor_samples(utc, cpu_temp_c, cpu_w) VALUES ($utc, $t, $w);";
        cmd.Parameters.AddWithValue("$utc", Iso(utc));
        cmd.Parameters.AddWithValue("$t", (object?)tempC ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$w", (object?)packageW ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Saved CPU readings in [from, to), oldest first, reduced to at most <paramref name="maxPoints"/>.</summary>
    public IReadOnlyList<SensorPoint> SensorSeries(DateTime from, DateTime to, int maxPoints)
    {
        var list = new List<SensorPoint>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT utc, cpu_temp_c, cpu_w FROM sensor_samples WHERE utc >= $from AND utc < $to ORDER BY utc;";
        cmd.Parameters.AddWithValue("$from", Iso(from));
        cmd.Parameters.AddWithValue("$to", Iso(to));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SensorPoint(Parse(r.GetString(0)), r.IsDBNull(1) ? null : r.GetDouble(1), r.IsDBNull(2) ? null : r.GetDouble(2)));
        return Sensors.Downsample(list, from, to, maxPoints);
    }

    /// <summary>Saves used/free space of each fixed drive at one moment.</summary>
    public void InsertVolumes(DateTime utc, IEnumerable<VolumeDto> vols)
    {
        using var con = Open();
        using var tx = con.BeginTransaction();
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO volume_samples(utc, drive, total, free) VALUES ($utc, $d, $t, $f);";
        var pD = cmd.Parameters.Add("$d", SqliteType.Text);
        var pT = cmd.Parameters.Add("$t", SqliteType.Integer);
        var pF = cmd.Parameters.Add("$f", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$utc", Iso(utc));
        foreach (var v in vols) { pD.Value = v.Name; pT.Value = v.TotalBytes; pF.Value = v.FreeBytes; cmd.ExecuteNonQuery(); }
        tx.Commit();
    }

    /// <summary>Saves file changes seen in the NTFS change journal during one sample.</summary>
    public void InsertFileChanges(IEnumerable<FileChange> changes)
    {
        using var con = Open();
        using var tx = con.BeginTransaction();
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO file_changes(utc, drive, path, delta, size, writes, kind) VALUES ($utc, $d, $p, $delta, $size, $w, $k);";
        var pU = cmd.Parameters.Add("$utc", SqliteType.Text);
        var pD = cmd.Parameters.Add("$d", SqliteType.Text);
        var pP = cmd.Parameters.Add("$p", SqliteType.Text);
        var pDe = cmd.Parameters.Add("$delta", SqliteType.Integer);
        var pS = cmd.Parameters.Add("$size", SqliteType.Integer);
        var pW = cmd.Parameters.Add("$w", SqliteType.Integer);
        var pK = cmd.Parameters.Add("$k", SqliteType.Text);
        foreach (var c in changes)
        {
            pU.Value = Iso(c.Utc); pD.Value = c.Drive; pP.Value = c.Path; pDe.Value = c.DeltaBytes;
            pS.Value = (object?)c.SizeBytes ?? DBNull.Value; pW.Value = c.Writes; pK.Value = c.Kind;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Used space per drive over [from, to): at most maxPoints per drive (the last reading in each bucket).</summary>
    public StorageSeriesDto StorageSeries(DateTime from, DateTime to, int maxPoints)
    {
        var byDrive = new Dictionary<string, (long Total, List<(DateTime Utc, long Used)> Pts)>(StringComparer.OrdinalIgnoreCase);
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT utc, drive, total, free FROM volume_samples WHERE utc >= $from AND utc < $to ORDER BY utc;";
        cmd.Parameters.AddWithValue("$from", Iso(from));
        cmd.Parameters.AddWithValue("$to", Iso(to));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var d = r.GetString(1);
            if (!byDrive.TryGetValue(d, out var e)) byDrive[d] = e = (0, new());
            e.Pts.Add((Parse(r.GetString(0)), r.GetInt64(2) - r.GetInt64(3)));
            byDrive[d] = (r.GetInt64(2), e.Pts);
        }
        var span = Math.Max(1, (to - from).Ticks / Math.Max(2, maxPoints));
        return new StorageSeriesDto(byDrive.OrderBy(k => k.Key).Select(k => new DriveSeriesDto(k.Key, k.Value.Total,
            k.Value.Pts.GroupBy(p => (p.Utc - from).Ticks / span).Select(g => g.Last())
                .Select(p => new object?[] { p.Utc.ToString("O", CultureInfo.InvariantCulture), p.Used }).ToList())).ToList());
    }

    /// <summary>
    /// What changed on the disks in [from, to): used space per drive at the start and end, bytes read and written per
    /// app (all drives), and the files that grew, shrank, appeared, disappeared or were written most (optionally one drive).
    /// </summary>
    public StorageStatementDto StorageStatement(DateTime fromUtc, DateTime toUtc, string? drive, Func<string?, string, string> displayName)
    {
        var from = Iso(fromUtc); var to = Iso(toUtc);
        using var con = Open();
        var drives = new List<DriveChangeDto>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT drive, MAX(total),
                  (SELECT total - free FROM volume_samples v2 WHERE v2.drive = v.drive AND v2.utc >= $from AND v2.utc < $to ORDER BY utc LIMIT 1),
                  (SELECT total - free FROM volume_samples v3 WHERE v3.drive = v.drive AND v3.utc >= $from AND v3.utc < $to ORDER BY utc DESC LIMIT 1)
                FROM volume_samples v WHERE utc >= $from AND utc < $to GROUP BY drive ORDER BY drive;
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            using var r = cmd.ExecuteReader();
            while (r.Read()) drives.Add(new DriveChangeDto(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)));
        }
        var apps = new List<DiskAppTotalDto>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT name, MAX(path), SUM(read_bytes), SUM(write_bytes) FROM process_samples
                WHERE utc >= $from AND utc < $to GROUP BY lower(name)
                HAVING SUM(read_bytes) + SUM(write_bytes) > 0 ORDER BY SUM(write_bytes) DESC LIMIT 40;
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var name = r.GetString(0);
                var path = r.IsDBNull(1) ? null : r.GetString(1);
                apps.Add(new DiskAppTotalDto(name.ToLowerInvariant(), displayName(path, name), r.GetInt64(2), r.GetInt64(3)));
            }
        }
        var files = new List<FileChangeDto>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT path, drive, SUM(delta), SUM(writes), MAX(utc), GROUP_CONCAT(DISTINCT kind),
                  (SELECT size FROM file_changes f2 WHERE f2.path = f.path AND f2.utc >= $from AND f2.utc < $to ORDER BY utc DESC LIMIT 1)
                FROM file_changes f WHERE utc >= $from AND utc < $to AND ($drive IS NULL OR drive = $drive)
                GROUP BY path ORDER BY ABS(SUM(delta)) DESC, SUM(writes) DESC LIMIT 100;
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            cmd.Parameters.AddWithValue("$drive", (object?)drive ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                files.Add(new FileChangeDto(r.GetString(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(6) ? null : r.GetInt64(6),
                    r.GetInt64(3), r.GetString(5), Parse(r.GetString(4))));
        }
        return new StorageStatementDto(fromUtc, toUtc, drives, apps, files);
    }

    public void InsertProcesses(IEnumerable<ProcessSample> procs)
    {
        using var con = Open();
        using var tx = con.BeginTransaction();
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO process_samples(utc, pid, parent_pid, name, path, cpu_percent, cpu_ms_delta,
                                        working_set_bytes, service_names, energy_mwh, chip_mwh, read_bytes, write_bytes)
            VALUES ($utc, $pid, $ppid, $name, $path, $cpu, $cpuMs, $ws, $svc, $energy, $chip, $rb, $wb);
            """;
        var pUtc = cmd.Parameters.Add("$utc", SqliteType.Text);
        var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var pPpid = cmd.Parameters.Add("$ppid", SqliteType.Integer);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
        var pCpu = cmd.Parameters.Add("$cpu", SqliteType.Real);
        var pCpuMs = cmd.Parameters.Add("$cpuMs", SqliteType.Integer);
        var pWs = cmd.Parameters.Add("$ws", SqliteType.Integer);
        var pSvc = cmd.Parameters.Add("$svc", SqliteType.Text);
        var pEnergy = cmd.Parameters.Add("$energy", SqliteType.Real);
        var pChip = cmd.Parameters.Add("$chip", SqliteType.Real);
        var pRb = cmd.Parameters.Add("$rb", SqliteType.Integer);
        var pWb = cmd.Parameters.Add("$wb", SqliteType.Integer);

        foreach (var p in procs)
        {
            pUtc.Value = Iso(p.Utc);
            pPid.Value = p.Pid;
            pPpid.Value = p.ParentPid;
            pName.Value = p.Name;
            pPath.Value = (object?)p.Path ?? DBNull.Value;
            pCpu.Value = p.CpuPercent;
            pCpuMs.Value = p.CpuMsDelta;
            pWs.Value = p.WorkingSetBytes;
            pSvc.Value = (object?)p.ServiceNames ?? DBNull.Value;
            pEnergy.Value = p.EnergyMwh;
            pChip.Value = p.ChipMwh;
            pRb.Value = p.ReadBytes;
            pWb.Value = p.WriteBytes;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void InsertEvent(PowerEvent e)
    {
        using var con = Open();
        using var tx = con.BeginTransaction();
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO power_events(utc, kind, percent, detail) VALUES ($utc, $kind, $percent, $detail);
            """;
        cmd.Parameters.AddWithValue("$utc", Iso(e.Utc));
        cmd.Parameters.AddWithValue("$kind", e.Kind);
        cmd.Parameters.AddWithValue("$percent", e.Percent);
        cmd.Parameters.AddWithValue("$detail", (object?)e.Detail ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void InsertAlert(AlertDto a)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "INSERT INTO alerts(utc, kind, pid, name, message) VALUES ($utc, $kind, $pid, $name, $msg);";
        cmd.Parameters.AddWithValue("$utc", Iso(a.Utc));
        cmd.Parameters.AddWithValue("$kind", a.Kind);
        cmd.Parameters.AddWithValue("$pid", a.Pid);
        cmd.Parameters.AddWithValue("$name", a.Name);
        cmd.Parameters.AddWithValue("$msg", a.Message);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Alerts strictly newer than <paramref name="sinceUtc"/>, oldest first.</summary>
    public List<AlertDto> AlertsSince(DateTime sinceUtc)
    {
        var list = new List<AlertDto>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT utc, kind, pid, name, message FROM alerts WHERE utc > $since ORDER BY utc LIMIT 500;";
        cmd.Parameters.AddWithValue("$since", Iso(sinceUtc));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new AlertDto(Parse(r.GetString(0)), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4)));
        return list;
    }

    /// <summary>Reads a value from the meta table, or null.</summary>
    public string? GetMeta(string key)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Writes (or deletes, when <paramref name="value"/> is null) a value in the meta table.</summary>
    public void SetMeta(string key, string? value)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        if (value is null)
            cmd.CommandText = "DELETE FROM meta WHERE key = $k;";
        else
        {
            cmd.CommandText = "INSERT INTO meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v;";
            cmd.Parameters.AddWithValue("$v", value);
        }
        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Hours awake on battery in [from, to) and the percent dropped over them. Only pairs of rows that are
    /// both on battery and at most 10 minutes apart count, so sleep and charging are left out.
    /// </summary>
    public (double Hours, double PercentDropped) DrainStats(DateTime fromUtc, DateTime toUtc)
    {
        double hours = 0, dropped = 0;
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT utc, percent, on_ac FROM battery_samples
            WHERE utc >= $from AND utc < $to AND percent >= 0 ORDER BY utc;
            """;
        cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
        cmd.Parameters.AddWithValue("$to", Iso(toUtc));
        using var r = cmd.ExecuteReader();
        DateTime? prevUtc = null; int prevPct = 0; bool prevAc = true;
        while (r.Read())
        {
            var utc = Parse(r.GetString(0));
            int pct = r.GetInt32(1);
            bool ac = r.GetInt32(2) == 1;
            if (prevUtc is { } pu && !prevAc && !ac && utc - pu <= MaxContinuousGap)
            {
                hours += (utc - pu).TotalHours;
                dropped += Math.Max(0, prevPct - pct);
            }
            prevUtc = utc; prevPct = pct; prevAc = ac;
        }
        return (hours, dropped);
    }

    public int Count(string table)
    {
        if (!SampleTables.Contains(table))
            throw new ArgumentException($"Unknown table: {table}", nameof(table));

        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Deletes battery and process rows older than RetentionDays before <paramref name="utc"/>.
    /// Pass the current time (UtcNow) from the caller.
    /// </summary>
    public void PurgeOlderThan(DateTime utc)
    {
        var cutoff = Iso(utc.AddDays(-RetentionDays));
        using var con = Open();
        using var tx = con.BeginTransaction();
        using (var cmd = con.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM battery_samples WHERE utc < $cutoff;
                DELETE FROM process_samples WHERE utc < $cutoff;
                DELETE FROM sensor_samples WHERE utc < $cutoff;
                DELETE FROM volume_samples WHERE utc < $cutoff;
                DELETE FROM file_changes WHERE utc < $cutoff;
                DELETE FROM process_hours WHERE hour_utc < $cutoff;
                DELETE FROM process_hours_done WHERE hour_utc < $cutoff;
                DELETE FROM rollup_hours WHERE hour_utc < $rollupCutoff;
                DELETE FROM rollup_apps WHERE hour_utc < $rollupCutoff;
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            cmd.Parameters.AddWithValue("$rollupCutoff", Iso(utc.AddDays(-RollupRetentionDays)));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Returns the newest <paramref name="n"/> battery rows, oldest first.</summary>
    public IReadOnlyList<BatterySample> RecentBattery(int n)
    {
        var list = new List<BatterySample>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT utc, percent, on_ac, rate_mw, remaining_mwh, full_mwh
            FROM battery_samples ORDER BY utc DESC LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$n", n);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new BatterySample(
                Parse(r.GetString(0)),
                r.GetInt32(1),
                r.GetInt32(2) == 1,
                r.IsDBNull(3) ? null : r.GetInt32(3),
                r.IsDBNull(4) ? null : r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetInt32(5)));
        }
        list.Reverse();
        return list;
    }

    /// <summary>Longest gap between two battery rows that still counts as one continuous interval.</summary>
    /// <summary>Two battery samples closer than this count as the monitor running in between (3 x the 30 s interval, 90 s).</summary>
    public static readonly TimeSpan CoverageGap = TimeSpan.FromSeconds(90);

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private static readonly TimeSpan MaxContinuousGap = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Battery rows in [from, to), downsampled to at most <paramref name="maxPoints"/> points.
    /// The first and last rows and every row where the AC state changes are always kept so that
    /// charging stretches survive; the rest are spread evenly by index.
    /// </summary>
    public List<BatteryPoint> BatterySeries(DateTime fromUtc, DateTime toUtc, int maxPoints)
    {
        var all = new List<BatteryPoint>();
        using (var con = Open())
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT utc, percent, rate_mw, on_ac FROM battery_samples
                WHERE utc >= $from AND utc < $to AND percent >= 0 ORDER BY utc;
                """;
            cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
            cmd.Parameters.AddWithValue("$to", Iso(toUtc));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                all.Add(new BatteryPoint(Parse(r.GetString(0)), r.GetInt32(1),
                    r.IsDBNull(2) ? null : r.GetInt32(2), r.GetInt32(3) == 1));
        }

        maxPoints = Math.Clamp(maxPoints, 2, 5000);
        return Downsample(all, maxPoints);
    }

    internal static List<BatteryPoint> Downsample(List<BatteryPoint> all, int maxPoints)
    {
        if (all.Count <= maxPoints) return all;

        var keep = new SortedSet<int> { 0, all.Count - 1 };
        for (int i = 1; i < all.Count && keep.Count < maxPoints; i++)
            if (all[i].OnAc != all[i - 1].OnAc)
            {
                keep.Add(i - 1);
                if (keep.Count < maxPoints) keep.Add(i);
            }

        int slots = maxPoints - keep.Count;
        if (slots > 0)
        {
            double step = (all.Count - 1) / (double)(slots + 1);
            for (int k = 1; k <= slots; k++) keep.Add((int)Math.Round(k * step));
        }
        // Rounding can collide with forced indices, so the result may be a point or two short.
        return keep.Take(maxPoints).Select(i => all[i]).ToList();
    }

    /// <summary>
    /// Energy statement for [from, to). Apps are grouped by exe name (case-insensitive) and carry
    /// their PIDs as children. <paramref name="displayName"/> maps (path, exe name) to a friendly name.
    /// </summary>
    public StatementDto Statement(DateTime fromUtc, DateTime toUtc, Func<string?, string, string>? displayName = null)
    {
        displayName ??= static (_, exe) => exe;
        var from = Iso(fromUtc);
        var to = Iso(toUtc);

        double baseline = 0;
        double charged = 0;
        double? fullMwh = null;
        double recorded = 0;
        var apps = new List<AppDto>();

        using (var con = Open())
        {
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(SUM(baseline_mwh), 0) FROM battery_samples WHERE utc >= $from AND utc < $to;";
                cmd.Parameters.AddWithValue("$from", from);
                cmd.Parameters.AddWithValue("$to", to);
                baseline = Convert.ToDouble(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT utc, rate_mw FROM battery_samples
                    WHERE utc >= $from AND utc < $to ORDER BY utc;
                    """;
                cmd.Parameters.AddWithValue("$from", from);
                cmd.Parameters.AddWithValue("$to", to);
                using var r = cmd.ExecuteReader();
                DateTime? prevUtc = null;
                int prevRate = 0;
                while (r.Read())
                {
                    var utc = Parse(r.GetString(0));
                    if (prevUtc is { } pu && prevRate > 0 && utc - pu <= MaxContinuousGap)
                        charged += prevRate * (utc - pu).TotalHours;
                    if (prevUtc is { } pc && utc - pc <= CoverageGap) recorded += (utc - pc).TotalSeconds;
                    prevUtc = utc;
                    prevRate = r.IsDBNull(1) ? 0 : r.GetInt32(1);
                }
            }

            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT full_mwh FROM battery_samples
                    WHERE full_mwh IS NOT NULL AND utc < $to ORDER BY utc DESC LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$to", to);
                if (cmd.ExecuteScalar() is long full) fullMwh = full;
            }

            using (var cmd = con.CreateCommand())
            {
                UseProcessTotals(con, cmd, fromUtc, toUtc);
                using var r = cmd.ExecuteReader();
                var groups = new Dictionary<string, List<(ChildDto Child, DateTime First, DateTime Last)>>(StringComparer.OrdinalIgnoreCase);
                while (r.Read())
                {
                    double energy = r.GetDouble(4);
                    double cpuSec = r.GetInt64(5) / 1000.0;
                    if (energy <= 0 && cpuSec <= 0) continue;
                    var first = Parse(r.GetString(6));
                    var last = Parse(r.GetString(7));
                    var name = r.GetString(1);
                    var child = new ChildDto(r.GetInt32(0), name, r.IsDBNull(2) ? null : r.GetString(2),
                        r.IsDBNull(3) ? null : r.GetString(3), energy, cpuSec, (last - first).TotalSeconds, r.GetDouble(8));
                    if (!groups.TryGetValue(name, out var list)) groups[name] = list = new();
                    list.Add((child, first, last));
                }

                foreach (var (key, list) in groups)
                {
                    var kids = list.Select(x => x.Child).OrderByDescending(c => c.EnergyMwh).ThenByDescending(c => c.CpuSeconds).ToList();
                    var path = kids.FirstOrDefault(c => c.Path is not null)?.Path;
                    apps.Add(new AppDto(key.ToLowerInvariant(), displayName(path, kids[0].Name), path,
                        kids.Sum(c => c.EnergyMwh), (list.Max(x => x.Last) - list.Min(x => x.First)).TotalSeconds,
                        kids.Sum(c => c.CpuSeconds), kids, kids.Sum(c => c.ChipMwh)));
                }
            }
        }

        apps.Sort((a, b) => b.EnergyMwh.CompareTo(a.EnergyMwh));

        double drained = baseline / (1 - EnergyAttribution.ProcessShare);
        double unattributed = drained - baseline - apps.Sum(a => a.EnergyMwh);

        double slept = 0;
        // Sleeps that overlap the period, including one that began before it (last night's sleep still covers this
        // morning). The loss of a sleep that only partly overlaps is prorated by time.
        var sessions = SleepSessions(fromUtc.AddDays(-3), toUtc).Where(s => s.ResumeUtc > fromUtc).ToList();
        if (fullMwh is double fm)
            foreach (var s in sessions)
            {
                if (s.PercentLost <= 0 || s.DurationSeconds <= 0) continue;
                double inside = Math.Max(0, (Min(s.ResumeUtc, toUtc) - Max(s.SleepUtc, fromUtc)).TotalSeconds);
                slept += s.PercentLost / 100.0 * fm * Math.Min(1, inside / s.DurationSeconds);
            }

        // Time asleep is known without samples (nothing can run then), so it counts as covered.
        recorded += sessions.Sum(s => Math.Max(0, (Min(s.ResumeUtc, toUtc) - Max(s.SleepUtc, fromUtc)).TotalSeconds));
        double period = Math.Max(0, (Min(toUtc, DateTime.UtcNow) - fromUtc).TotalSeconds);
        recorded = Math.Min(recorded, period);

        return new StatementDto(fromUtc, toUtc, drained, charged, slept, baseline, unattributed, apps, recorded, period);
    }

    /// <summary>How long after an hour ends before it is summed, so its last samples are surely written.</summary>
    public static readonly TimeSpan HourSettle = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Sums each finished hour of process samples into process_hours, newest first. A day holds about a million raw
    /// rows, too many to add up on every statement request. One transaction per hour, so the collector is never held up
    /// for long. Returns how many hours were added.
    /// </summary>
    public int SummariseProcessHours(DateTime nowUtc, CancellationToken ct = default)
    {
        var end = FloorHour(nowUtc - HourSettle);
        using var con = Open();
        string? oldest;
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT MIN(utc) FROM process_samples;";
            oldest = cmd.ExecuteScalar() as string;
        }
        if (oldest is null) return 0;
        var first = FloorHour(Max(Parse(oldest), nowUtc.AddDays(-RetentionDays)));
        var done = DoneHours(con, first, end);

        int added = 0;
        for (var h = end.AddHours(-1); h >= first && !ct.IsCancellationRequested; h = h.AddHours(-1))
        {
            if (done.Contains(Iso(h))) continue;
            using var tx = con.BeginTransaction();
            using var cmd = con.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO process_hours(hour_utc, pid, name, path, service_names, energy_mwh, cpu_ms, first_utc, last_utc, chip_mwh)
                SELECT $hour, pid, name, MAX(path), MAX(service_names), SUM(energy_mwh), SUM(cpu_ms_delta), MIN(utc), MAX(utc), SUM(chip_mwh)
                FROM process_samples WHERE utc >= $hour AND utc < $next
                GROUP BY pid, name;
                INSERT INTO process_hours_done(hour_utc) VALUES ($hour);
                """;
            cmd.Parameters.AddWithValue("$hour", Iso(h));
            cmd.Parameters.AddWithValue("$next", Iso(h.AddHours(1)));
            cmd.ExecuteNonQuery();
            tx.Commit();
            added++;
        }
        return added;
    }

    private static HashSet<string> DoneHours(SqliteConnection con, DateTime from, DateTime to)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT hour_utc FROM process_hours_done WHERE hour_utc >= $from AND hour_utc < $to;";
        cmd.Parameters.AddWithValue("$from", Iso(from));
        cmd.Parameters.AddWithValue("$to", Iso(to));
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    /// <summary>
    /// Sets up the per-process totals for [from, to): whole hours already summed come from process_hours, everything
    /// else (the part hours at each end, and hours not summed yet) from the raw samples.
    /// </summary>
    private static void UseProcessTotals(SqliteConnection con, SqliteCommand cmd, DateTime fromUtc, DateTime toUtc)
    {
        var parts = new List<string>();
        void Add(bool summed, DateTime a, DateTime b)
        {
            if (b <= a) return;
            int i = parts.Count;
            parts.Add(summed
                ? $"SELECT pid, name, path, service_names, energy_mwh, cpu_ms, first_utc, last_utc, chip_mwh FROM process_hours WHERE hour_utc >= $a{i} AND hour_utc < $b{i}"
                : $"SELECT pid, name, path, service_names, energy_mwh, cpu_ms_delta AS cpu_ms, utc AS first_utc, utc AS last_utc, chip_mwh FROM process_samples WHERE utc >= $a{i} AND utc < $b{i}");
            cmd.Parameters.AddWithValue($"$a{i}", Iso(a));
            cmd.Parameters.AddWithValue($"$b{i}", Iso(b));
        }

        var start = fromUtc.Kind == DateTimeKind.Local ? fromUtc.ToUniversalTime() : fromUtc;
        var stop = toUtc.Kind == DateTimeKind.Local ? toUtc.ToUniversalTime() : toUtc;
        var hour = FloorHour(start);
        if (hour < start) hour = hour.AddHours(1);
        var done = DoneHours(con, hour, stop);

        var rawFrom = start;
        while (hour.AddHours(1) <= stop)
        {
            if (!done.Contains(Iso(hour))) { hour = hour.AddHours(1); continue; }
            var runStart = hour;
            while (hour.AddHours(1) <= stop && done.Contains(Iso(hour))) hour = hour.AddHours(1);
            Add(false, rawFrom, runStart);
            Add(true, runStart, hour);
            rawFrom = hour;
        }
        Add(false, rawFrom, stop);
        if (parts.Count == 0) Add(false, start, start.AddTicks(1));

        cmd.CommandText = "SELECT pid, name, MAX(path), MAX(service_names), SUM(energy_mwh), SUM(cpu_ms), MIN(first_utc), MAX(last_utc), SUM(chip_mwh) FROM ("
            + string.Join(" UNION ALL ", parts) + ") GROUP BY pid, name;";
    }

    /// <summary>
    /// Sleep sessions whose sleep event falls in [from, to): each "sleep" event paired with the
    /// next "resume". An unpaired sleep (still asleep) and a resume with no sleep are ignored.
    /// </summary>
    public List<SleepSessionDto> SleepSessions(DateTime fromUtc, DateTime toUtc)
    {
        var list = new List<SleepSessionDto>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT utc, kind, percent, detail FROM power_events
            WHERE kind IN ('sleep', 'resume') AND utc >= $from ORDER BY utc, id;
            """;
        cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
        using var r = cmd.ExecuteReader();
        (DateTime Utc, int Percent)? pending = null;
        while (r.Read())
        {
            var utc = Parse(r.GetString(0));
            if (r.GetString(1) == "sleep")
            {
                pending = (utc, r.GetInt32(2));
            }
            else if (pending is { } p)
            {
                pending = null;
                if (p.Utc >= toUtc) continue;
                int atResume = r.GetInt32(2);
                string? detail = r.IsDBNull(3) ? null : r.GetString(3);
                // The gauge can read higher after wake (charger plugged in at wake, or the battery re-estimated
                // its charge). A sleep never gains charge on its own, so report 0 lost and say why.
                if (atResume > p.Percent)
                    detail = (detail is null ? "" : detail + ". ") + $"Read {atResume}% after wake (charger or gauge update); counted as 0 lost";
                list.Add(new SleepSessionDto(p.Utc, utc, (utc - p.Utc).TotalSeconds, p.Percent, atResume,
                    Math.Max(0, p.Percent - atResume), detail));
            }
        }
        return list;
    }

    // ---- Stage 5a: rollups, health, charging rows, screen ----

    /// <summary>Start of the UTC hour containing <paramref name="utc"/>.</summary>
    public static DateTime FloorHour(DateTime utc) =>
        new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);

    /// <summary>Local hour of week for a UTC hour: Monday 00:00 is 0, Sunday 23:00 is 167.</summary>
    public static int HourOfWeek(DateTime utc, TimeZoneInfo tz)
    {
        var l = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);
        return (((int)l.DayOfWeek + 6) % 7) * 24 + l.Hour;
    }

    private sealed class HourAcc
    {
        public double BatMin, AcMin, Drop, Energy;
        public int Start = -1, End, Max = -1, Min = 101;
    }

    /// <summary>
    /// Rolls every complete hour that is not yet in rollup_hours, looking back over the raw retention window. Safe to
    /// call again: hours already rolled are left alone. Returns how many hours were added.
    /// </summary>
    public int RollupPending(DateTime nowUtc, Func<string?, string, string>? displayName = null, TimeZoneInfo? tz = null)
    {
        displayName ??= static (_, exe) => exe;
        tz ??= TimeZoneInfo.Local;
        var endHour = FloorHour(nowUtc);
        var from = endHour.AddDays(-RetentionDays);

        using var con = Open();
        var existing = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT hour_utc FROM rollup_hours WHERE hour_utc >= $from;";
            cmd.Parameters.AddWithValue("$from", Iso(from));
            using var r = cmd.ExecuteReader();
            while (r.Read()) existing.Add(r.GetString(0));
        }

        var acc = new SortedDictionary<DateTime, HourAcc>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT utc, percent, on_ac, COALESCE(baseline_mwh, 0) FROM battery_samples
                WHERE utc >= $from AND utc < $to AND percent >= 0 ORDER BY utc;
                """;
            cmd.Parameters.AddWithValue("$from", Iso(from));
            cmd.Parameters.AddWithValue("$to", Iso(endHour));
            using var r = cmd.ExecuteReader();
            DateTime? prevUtc = null; bool prevAc = false; int prevPct = 0;
            while (r.Read())
            {
                var utc = Parse(r.GetString(0));
                int pct = r.GetInt32(1);
                bool ac = r.GetInt32(2) == 1;
                double baseline = r.GetDouble(3);
                var hour = FloorHour(utc);
                if (!acc.TryGetValue(hour, out var a)) acc[hour] = a = new HourAcc();
                if (a.Start < 0) a.Start = pct;
                a.End = pct;
                a.Max = Math.Max(a.Max, pct);
                a.Min = Math.Min(a.Min, pct);
                a.Energy += baseline / (1 - EnergyAttribution.ProcessShare);
                if (prevUtc is { } pu && utc - pu <= MaxContinuousGap)
                {
                    double mins = (utc - pu).TotalMinutes;
                    if (!prevAc && !ac) { a.BatMin += mins; a.Drop += Math.Max(0, prevPct - pct); }
                    else if (prevAc && ac) a.AcMin += mins;
                }
                prevUtc = utc; prevAc = ac; prevPct = pct;
            }
        }

        var todo = acc.Where(kv => !existing.Contains(Iso(kv.Key))).ToList();
        if (todo.Count == 0) return 0;

        // App energy per hour: group by exe, name it as the Statement does, then merge equal names.
        var apps = new Dictionary<(DateTime, string), double>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT substr(utc, 1, 13), name, MAX(path), SUM(energy_mwh) FROM process_samples
                WHERE utc >= $from AND utc < $to AND energy_mwh > 0 GROUP BY substr(utc, 1, 13), name;
                """;
            cmd.Parameters.AddWithValue("$from", Iso(from));
            cmd.Parameters.AddWithValue("$to", Iso(endHour));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var hour = Parse(r.GetString(0) + ":00:00Z");
                var label = displayName(r.IsDBNull(2) ? null : r.GetString(2), r.GetString(1));
                apps[(hour, label)] = apps.GetValueOrDefault((hour, label)) + r.GetDouble(3);
            }
        }

        using var tx = con.BeginTransaction();
        using var ins = con.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT OR REPLACE INTO rollup_hours(hour_utc, how, battery_minutes, ac_minutes, pct_drop_on_battery, energy_mwh,
                pct_per_hour, start_pct, end_pct, max_pct, min_pct)
            VALUES ($h, $how, $bm, $am, $drop, $e, $pph, $s, $en, $mx, $mn);
            """;
        var pH = ins.Parameters.Add("$h", SqliteType.Text);
        var pHow = ins.Parameters.Add("$how", SqliteType.Integer);
        var pBm = ins.Parameters.Add("$bm", SqliteType.Real);
        var pAm = ins.Parameters.Add("$am", SqliteType.Real);
        var pDrop = ins.Parameters.Add("$drop", SqliteType.Real);
        var pE = ins.Parameters.Add("$e", SqliteType.Real);
        var pPph = ins.Parameters.Add("$pph", SqliteType.Real);
        var pS = ins.Parameters.Add("$s", SqliteType.Integer);
        var pEn = ins.Parameters.Add("$en", SqliteType.Integer);
        var pMx = ins.Parameters.Add("$mx", SqliteType.Integer);
        var pMn = ins.Parameters.Add("$mn", SqliteType.Integer);
        using var insApp = con.CreateCommand();
        insApp.Transaction = tx;
        insApp.CommandText = "INSERT OR REPLACE INTO rollup_apps(hour_utc, app, energy_mwh) VALUES ($h, $a, $e);";
        var aH = insApp.Parameters.Add("$h", SqliteType.Text);
        var aA = insApp.Parameters.Add("$a", SqliteType.Text);
        var aE = insApp.Parameters.Add("$e", SqliteType.Real);

        foreach (var (hour, a) in todo)
        {
            pH.Value = Iso(hour);
            pHow.Value = HourOfWeek(hour, tz);
            pBm.Value = a.BatMin; pAm.Value = a.AcMin; pDrop.Value = a.Drop; pE.Value = a.Energy;
            pPph.Value = a.BatMin > 0 ? a.Drop / (a.BatMin / 60.0) : DBNull.Value;
            pS.Value = a.Start; pEn.Value = a.End; pMx.Value = a.Max; pMn.Value = a.Min;
            ins.ExecuteNonQuery();
        }
        var rolled = todo.Select(t => t.Key).ToHashSet();
        foreach (var ((hour, label), mwh) in apps)
        {
            if (!rolled.Contains(hour)) continue;
            aH.Value = Iso(hour); aA.Value = label; aE.Value = mwh;
            insApp.ExecuteNonQuery();
        }
        tx.Commit();
        return todo.Count;
    }

    /// <summary>Hourly rollups with hour_utc at or after <paramref name="fromUtc"/>, oldest first.</summary>
    public List<HourRollup> Hours(DateTime fromUtc)
    {
        var list = new List<HourRollup>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT hour_utc, how, battery_minutes, ac_minutes, pct_drop_on_battery, energy_mwh, pct_per_hour,
                   start_pct, end_pct, max_pct, min_pct
            FROM rollup_hours WHERE hour_utc >= $from ORDER BY hour_utc;
            """;
        cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new HourRollup(Parse(r.GetString(0)), r.GetInt32(1), r.GetDouble(2), r.GetDouble(3), r.GetDouble(4),
                r.GetDouble(5), r.IsDBNull(6) ? null : r.GetDouble(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10)));
        return list;
    }

    /// <summary>Per-app hourly energy with hour_utc at or after <paramref name="fromUtc"/>.</summary>
    public List<AppHourEnergy> AppEnergy(DateTime fromUtc)
    {
        var list = new List<AppHourEnergy>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT hour_utc, app, energy_mwh FROM rollup_apps WHERE hour_utc >= $from;";
        cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new AppHourEnergy(Parse(r.GetString(0)), r.GetString(1), r.GetDouble(2)));
        return list;
    }

    /// <summary>Stores one capacity reading. With <paramref name="overwrite"/> false an existing day is kept.</summary>
    public void UpsertHealth(string day, int designMwh, int fullMwh, int? cycles, bool overwrite)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = overwrite
            ? "INSERT OR REPLACE INTO health(day, design_mwh, full_mwh, cycles) VALUES ($d, $de, $f, $c);"
            : "INSERT OR IGNORE INTO health(day, design_mwh, full_mwh, cycles) VALUES ($d, $de, $f, $c);";
        cmd.Parameters.AddWithValue("$d", day);
        cmd.Parameters.AddWithValue("$de", designMwh);
        cmd.Parameters.AddWithValue("$f", fullMwh);
        cmd.Parameters.AddWithValue("$c", NullIfNull(cycles));
        cmd.ExecuteNonQuery();
    }

    public List<HealthRow> HealthRows()
    {
        var list = new List<HealthRow>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT day, design_mwh, full_mwh, cycles FROM health ORDER BY day;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new HealthRow(r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt32(3)));
        return list;
    }

    /// <summary>Raw battery rows in [from, to) for charging analysis, oldest first.</summary>
    public List<ChargeRow> ChargeRows(DateTime fromUtc, DateTime toUtc)
    {
        var list = new List<ChargeRow>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT utc, percent, on_ac, rate_mw FROM battery_samples
            WHERE utc >= $from AND utc < $to AND percent >= 0 ORDER BY utc;
            """;
        cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
        cmd.Parameters.AddWithValue("$to", Iso(toUtc));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new ChargeRow(Parse(r.GetString(0)), r.GetInt32(1), r.GetInt32(2) == 1, r.IsDBNull(3) ? null : r.GetInt32(3)));
        return list;
    }

    /// <summary>
    /// Stores a screen_on or screen_off event unless the screen is already in that state.
    /// Returns false when nothing was stored.
    /// </summary>
    public bool RecordScreen(DateTime utc, bool on, int percent)
    {
        string kind = on ? "screen_on" : "screen_off";
        // Check and insert in one statement: SQLite runs it atomically, so two calls arriving at once (the tray can
        // report the same change twice at wake) store the change only once.
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO power_events(utc, kind, percent, detail)
            SELECT $utc, $kind, $percent, NULL
            WHERE COALESCE((SELECT kind FROM power_events WHERE kind IN ('screen_on','screen_off')
                            ORDER BY utc DESC, id DESC LIMIT 1), '') <> $kind;
            """;
        cmd.Parameters.AddWithValue("$utc", Iso(utc));
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$percent", Math.Max(0, percent));
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>True when an event of <paramref name="kind"/> was stored at or after <paramref name="sinceUtc"/>.</summary>
    public bool HasEventSince(string kind, DateTime sinceUtc)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM power_events WHERE kind = $kind AND utc >= $since);";
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$since", Iso(sinceUtc));
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    }

    /// <summary>
    /// Time and energy split into screen on, screen off while awake, and asleep, for [from, to). Awake time comes from
    /// pairs of battery rows at most 10 minutes apart; each pair takes the screen state at its midpoint. Energy is the
    /// measured battery energy of the pair (zero on AC). Time before the first screen event is left out.
    /// </summary>
    public ScreenSplitDto ScreenSplit(DateTime fromUtc, DateTime toUtc)
    {
        var events = new List<(DateTime Utc, bool On)>();
        using var con = Open();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT utc, kind FROM power_events
                WHERE kind IN ('screen_on','screen_off') AND utc < $to ORDER BY utc, id;
                """;
            cmd.Parameters.AddWithValue("$to", Iso(toUtc));
            using var r = cmd.ExecuteReader();
            while (r.Read()) events.Add((Parse(r.GetString(0)), r.GetString(1) == "screen_on"));
        }
        if (events.Count == 0) return new ScreenSplitDto(false, 0, 0, 0, 0, 0, 0);

        bool? StateAt(DateTime t)
        {
            bool? s = null;
            foreach (var e in events) { if (e.Utc <= t) s = e.On; else break; }
            return s;
        }

        double onS = 0, onE = 0, offS = 0, offE = 0;
        double? fullMwh = null;
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT utc, COALESCE(baseline_mwh, 0) FROM battery_samples
                WHERE utc >= $from AND utc < $to AND percent >= 0 ORDER BY utc;
                """;
            cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
            cmd.Parameters.AddWithValue("$to", Iso(toUtc));
            using var r = cmd.ExecuteReader();
            DateTime? prev = null;
            while (r.Read())
            {
                var utc = Parse(r.GetString(0));
                double mwh = r.GetDouble(1) / (1 - EnergyAttribution.ProcessShare);
                if (prev is { } pu && utc - pu <= MaxContinuousGap && StateAt(pu + (utc - pu) / 2) is bool on)
                {
                    double sec = (utc - pu).TotalSeconds;
                    if (on) { onS += sec; onE += mwh; } else { offS += sec; offE += mwh; }
                }
                prev = utc;
            }
        }
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT full_mwh FROM battery_samples WHERE full_mwh IS NOT NULL AND utc < $to ORDER BY utc DESC LIMIT 1;";
            cmd.Parameters.AddWithValue("$to", Iso(toUtc));
            if (cmd.ExecuteScalar() is long full) fullMwh = full;
        }

        double asleepS = 0, asleepE = 0;
        foreach (var s in SleepSessions(fromUtc, toUtc))
        {
            var a = s.SleepUtc < fromUtc ? fromUtc : s.SleepUtc;
            var b = s.ResumeUtc > toUtc ? toUtc : s.ResumeUtc;
            if (b > a) asleepS += (b - a).TotalSeconds;
            if (fullMwh is double fm && s.PercentLost > 0) asleepE += s.PercentLost / 100.0 * fm;
        }
        return new ScreenSplitDto(true, onS, onE, offS, offE, asleepS, asleepE);
    }

    // ---- Stage 5b: startup changes, boot energy, export, weekly numbers ----

    /// <summary>Stores a startup change and returns its id.</summary>
    public long InsertStartupChange(StartupChangeDto c)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO startup_changes(utc, item_id, name, kind, prev_state, new_state, undone_utc, per_day_mwh)
            VALUES ($utc, $id, $name, $kind, $prev, $new, $undone, $perday);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$utc", Iso(c.Utc));
        cmd.Parameters.AddWithValue("$id", c.ItemId);
        cmd.Parameters.AddWithValue("$name", c.Name);
        cmd.Parameters.AddWithValue("$kind", c.Kind);
        cmd.Parameters.AddWithValue("$prev", c.Prev);
        cmd.Parameters.AddWithValue("$new", c.New);
        cmd.Parameters.AddWithValue("$undone", c.UndoneUtc is DateTime u ? Iso(u) : DBNull.Value);
        cmd.Parameters.AddWithValue("$perday", NullIfNull(c.PerDayMwh));
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Newest changes first.</summary>
    public List<StartupChangeDto> StartupChanges(int limit = 50)
    {
        var list = new List<StartupChangeDto>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT id, utc, item_id, name, kind, prev_state, new_state, undone_utc, per_day_mwh
            FROM startup_changes ORDER BY id DESC LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new StartupChangeDto(r.GetInt64(0), Parse(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetString(6), r.IsDBNull(7) ? null : Parse(r.GetString(7)), r.IsDBNull(8) ? null : r.GetDouble(8)));
        return list;
    }

    public StartupChangeDto? StartupChange(long id) =>
        StartupChanges(10000).FirstOrDefault(c => c.Id == id);

    /// <summary>Marks a change as undone. False when it does not exist or was already undone.</summary>
    public bool MarkStartupUndone(long id, DateTime utc)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "UPDATE startup_changes SET undone_utc = $u WHERE id = $id AND undone_utc IS NULL;";
        cmd.Parameters.AddWithValue("$u", Iso(utc));
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// Energy per app (named as the Statement names them) in [from, to) from the raw process rows, whether any process row
    /// exists in the first <paramref name="withinMinutes"/> minutes of the span (the service was up), and the battery rows' AC state there.
    /// </summary>
    public (bool ServiceWasUp, bool AnyOnBattery, List<(string Name, double Mwh)> Apps) EnergyInSpan(
        DateTime fromUtc, DateTime toUtc, int withinMinutes, Func<string?, string, string> displayName)
    {
        using var con = Open();
        bool up;
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM process_samples WHERE utc >= $from AND utc < $lim;";
            cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
            cmd.Parameters.AddWithValue("$lim", Iso(fromUtc.AddMinutes(withinMinutes)));
            up = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
        bool onBattery;
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM battery_samples WHERE utc >= $from AND utc < $to AND on_ac = 0;";
            cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
            cmd.Parameters.AddWithValue("$to", Iso(toUtc));
            onBattery = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT name, MAX(path), SUM(energy_mwh) FROM process_samples
                WHERE utc >= $from AND utc < $to AND energy_mwh > 0 GROUP BY name;
                """;
            cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
            cmd.Parameters.AddWithValue("$to", Iso(toUtc));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var label = displayName(r.IsDBNull(1) ? null : r.GetString(1), r.GetString(0));
                map[label] = map.GetValueOrDefault(label) + r.GetDouble(2);
            }
        }
        return (up, onBattery, map.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList());
    }

    /// <summary>Raw battery rows for CSV export, oldest first: utc, percent, on_ac, rate_mw, remaining_mwh, full_mwh.</summary>
    public List<(DateTime Utc, int Percent, bool OnAc, int? RateMw, int? RemainingMwh, int? FullMwh)> ExportBattery(DateTime fromUtc, DateTime toUtc)
    {
        var list = new List<(DateTime, int, bool, int?, int?, int?)>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT utc, percent, on_ac, rate_mw, remaining_mwh, full_mwh FROM battery_samples
            WHERE utc >= $from AND utc < $to ORDER BY utc;
            """;
        cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
        cmd.Parameters.AddWithValue("$to", Iso(toUtc));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((Parse(r.GetString(0)), r.GetInt32(1), r.GetInt32(2) == 1,
                r.IsDBNull(3) ? null : r.GetInt32(3), r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt32(5)));
        return list;
    }

    /// <summary>Hourly app energy rows in [from, to), oldest first.</summary>
    public List<AppHourEnergy> ExportApps(DateTime fromUtc, DateTime toUtc)
    {
        var list = new List<AppHourEnergy>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT hour_utc, app, energy_mwh FROM rollup_apps WHERE hour_utc >= $from AND hour_utc < $to ORDER BY hour_utc, energy_mwh DESC;";
        cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
        cmd.Parameters.AddWithValue("$to", Iso(toUtc));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new AppHourEnergy(Parse(r.GetString(0)), r.GetString(1), r.GetDouble(2)));
        return list;
    }

    /// <summary>How many alerts of <paramref name="kind"/> were raised in [from, to).</summary>
    public int AlertCount(string kind, DateTime fromUtc, DateTime toUtc)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM alerts WHERE kind = $k AND utc >= $from AND utc < $to;";
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$from", Iso(fromUtc));
        cmd.Parameters.AddWithValue("$to", Iso(toUtc));
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Releases pooled connections so the database file can be moved or deleted.</summary>
    public void Dispose() => SqliteConnection.ClearAllPools();

    private SqliteConnection Open()
    {
        var con = new SqliteConnection(_connectionString);
        con.Open();
        return con;
    }

    private static void Exec(SqliteConnection con, SqliteTransaction tx, string sql)
    {
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object NullIfNull<T>(T? value) where T : struct =>
        value.HasValue ? value.Value : DBNull.Value;

    internal static string Iso(DateTime utc)
    {
        var u = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return u.ToString("O", CultureInfo.InvariantCulture);
    }

    private static DateTime Parse(string iso) =>
        DateTime.Parse(iso, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}

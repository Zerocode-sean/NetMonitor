using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using NetMonitor.Analysis;

namespace NetMonitor.Data;

public sealed class Store
{
    private readonly string _connectionString;

    public Store(IOptions<ScannerOptions> options) =>
        _connectionString = new SqliteConnectionStringBuilder { DataSource = options.Value.DbPath }.ToString();

    // schema.sql is version 1. Every later change to the database goes here as a numbered step, so a database created by
    // an older release is upgraded in place, once, when a newer release starts. Never edit a step that has shipped.
    private static readonly (int Version, string Sql)[] Migrations =
    {
        (2, @"
            ALTER TABLE devices ADD COLUMN network_id TEXT;
            ALTER TABLE scans ADD COLUMN network_id TEXT;
            ALTER TABLE predictions ADD COLUMN verdict TEXT;
            ALTER TABLE predictions ADD COLUMN verdict_at INTEGER;
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS idx_scans_net_start ON scans(network_id, started_at);"),
        (3, @"ALTER TABLE scans ADD COLUMN link_type TEXT;")
    };

    public void Initialise()
    {
        var schema = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "schema.sql"));
        using var conn = Open();
        Exec(conn, null, schema);   // version 1; harmless on an existing database

        long version = Query(conn, "PRAGMA user_version", r => r.GetInt64(0)).First();
        foreach (var (to, sql) in Migrations.Where(m => m.Version > version).OrderBy(m => m.Version))
        {
            using var tx = conn.BeginTransaction();
            Exec(conn, tx, sql);
            Exec(conn, tx, $"PRAGMA user_version = {to}");
            tx.Commit();
        }
    }

    /// <summary>Persists one full sweep atomically: scan row, per-device readings,
    /// state transitions (new / offline / back online) and the event log.</summary>
    public void SaveScan(
        long startedAt, long finishedAt, string subnet, int probed,
        IReadOnlyList<HostResult> results, IReadOnlyDictionary<string, string> arp, int missesBeforeOffline,
        string networkId, int reassociationMinutes = 10, string? linkType = null)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        var up = results.Where(r => r.IsUpGiven(arp)).ToList();
        long scanId = InsertId(conn, tx,
            "INSERT INTO scans(started_at, finished_at, subnet, hosts_probed, hosts_up, network_id, link_type) VALUES($s,$f,$n,$p,$u,$net,$link)",
            ("$s", startedAt), ("$f", finishedAt), ("$n", subnet), ("$p", probed), ("$u", up.Count), ("$net", networkId), ("$link", linkType));

        long ts = startedAt;
        var devices = LoadDevices(conn, tx);
        var seen = new HashSet<long>();

        // 1) Hosts that answered this scan.
        long window = reassociationMinutes * 60L;
        foreach (var r in up)
        {
            arp.TryGetValue(r.Ip, out var mac);
            var key = mac ?? PlaceholderKey(networkId, r.Ip);

            // Work out which known device this is: first by exact key (MAC, or placeholder for this address), then by
            // address, if a known device was at this address very recently. The second step covers two cases: the OS gave
            // no MAC this time, and the device's MAC changed (phones re-randomise it).
            devices.TryGetValue(key, out var match);
            if (match is null)
            {
                var sameIp = devices.Values
                    .Where(x => x.NetworkId == networkId && x.Ip == r.Ip && !seen.Contains(x.Id) && ts - x.LastSeen <= window)
                    .OrderBy(x => x.Key.StartsWith("ip:") ? 1 : 0)   // a device with a real MAC beats a no-MAC placeholder
                    .ThenByDescending(x => x.LastSeen)
                    .FirstOrDefault();
                if (sameIp is not null)
                {
                    match = sameIp;
                    if (mac is not null)
                    {
                        // New MAC for a known device: keep its history under the new MAC.
                        Exec(conn, tx,
                            "UPDATE devices SET device_key=$k, mac=$m, is_randomized_mac=$rnd WHERE id=$id",
                            ("$k", mac), ("$m", mac), ("$rnd", IsRandomized(mac) ? 1 : 0), ("$id", match.Id));
                        devices.Remove(match.Key);
                        match = match with { Key = mac };
                        devices[mac] = match;
                    }
                }
            }

            long id;
            if (match is null)
            {
                id = InsertId(conn, tx,
                    @"INSERT INTO devices(device_key, mac, ip, is_randomized_mac, first_seen, last_seen, current_status, status_since, network_id)
                      VALUES($k,$m,$ip,$rnd,$ts,$ts,'online',$ts,$net)",
                    ("$k", key), ("$m", mac), ("$ip", r.Ip), ("$rnd", IsRandomized(mac) ? 1 : 0), ("$ts", ts), ("$net", networkId));
                LogEvent(conn, tx, id, ts, "NEW_DEVICE", null, r.Ip);
            }
            else
            {
                id = match.Id;
                long since = match.Status == "online" ? match.StatusSince : ts;
                if (match.Status == "offline")
                    LogEvent(conn, tx, id, ts, "CAME_ONLINE", ts - match.StatusSince, null);

                Exec(conn, tx,
                    "UPDATE devices SET ip=$ip, last_seen=$ts, miss_count=0, current_status='online', status_since=$since, network_id=$net WHERE id=$id",
                    ("$ip", r.Ip), ("$ts", ts), ("$since", since), ("$net", networkId), ("$id", id));
            }
            seen.Add(id);

            // Placeholder rows (key "ip:<address>") are created when a device answers without a MAC and no known device
            // was there recently. Once the real MAC shows up at that address, fold the placeholder into the device.
            if (mac is not null)
            {
                foreach (var ghost in devices.Values.Where(x => x.NetworkId == networkId && x.Key == PlaceholderKey(networkId, r.Ip) && x.Id != id).ToList())
                {
                    MergeDevice(conn, tx, id, ghost.Id);
                    devices.Remove(ghost.Key);
                }
            }

            Exec(conn, tx,
                @"INSERT INTO readings(scan_id, device_id, ts, status, latency_ms, pings_sent, pings_ok, loss_pct, http_open, https_open, dns_open)
                  VALUES($sc,$d,$ts,'up',$lat,$ps,$po,$loss,$h,$hs,$dns)",
                ("$sc", scanId), ("$d", id), ("$ts", ts), ("$lat", r.AvgLatencyMs),
                ("$ps", r.PingsSent), ("$po", r.PingsOk), ("$loss", r.LossPct),
                ("$h", r.PortOpen(80) ? 1 : 0), ("$hs", r.PortOpen(443) ? 1 : 0), ("$dns", r.PortOpen(53) ? 1 : 0));
        }

        // 2) Known devices on THIS network that did NOT answer: record the miss (history matters for presence profiles),
        //    and flip to offline only after N consecutive misses to avoid flapping on a single dropped scan.
        //    Devices last seen on another network are left alone: being somewhere else is not an outage.
        foreach (var d in devices.Values.Where(d => !seen.Contains(d.Id) && d.NetworkId == networkId))
        {
            Exec(conn, tx,
                "INSERT INTO readings(scan_id, device_id, ts, status, loss_pct) VALUES($sc,$d,$ts,'down',100)",
                ("$sc", scanId), ("$d", d.Id), ("$ts", ts));

            int misses = d.MissCount + 1;
            if (d.Status == "online" && misses >= missesBeforeOffline)
            {
                // The outage starts at the first scan that could have seen the device and did not. That is the scan right
                // after it was last seen, except after a break (the app was closed, or this computer was on another network),
                // when it is the first scan after the break, so time nobody was watching never counts as downtime.
                long outageStart = ScalarNullableLong(conn, tx,
                    "SELECT MIN(started_at) FROM scans WHERE network_id=$n AND started_at > $l",
                    ("$n", networkId), ("$l", d.LastSeen)) ?? ts;
                Exec(conn, tx,
                    "UPDATE devices SET current_status='offline', status_since=$since, miss_count=$m WHERE id=$id",
                    ("$since", outageStart), ("$m", misses), ("$id", d.Id));
                LogEvent(conn, tx, d.Id, ts, "WENT_OFFLINE", null, null);
            }
            else
            {
                Exec(conn, tx, "UPDATE devices SET miss_count=$m WHERE id=$id", ("$m", misses), ("$id", d.Id));
            }
        }

        tx.Commit();
    }

    /// <summary>Rolls raw readings older than the retention window into hourly aggregates, then deletes them.
    /// The cutoff is aligned to the hour so each hour is rolled up exactly once.</summary>
    public void RollupAndPrune(int retentionDays)
    {
        long cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToUnixTimeSeconds() / 3600 * 3600;
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        Exec(conn, tx,
            @"INSERT INTO readings_hourly(device_id, hour_start, samples, up_samples, avg_latency_ms, max_latency_ms, avg_loss_pct)
              SELECT device_id, ts/3600*3600, COUNT(*), SUM(status='up'), AVG(latency_ms), MAX(latency_ms), AVG(loss_pct)
              FROM readings WHERE ts < $c GROUP BY device_id, ts/3600*3600
              ON CONFLICT(device_id, hour_start) DO NOTHING",
            ("$c", cutoff));
        Exec(conn, tx, "DELETE FROM readings WHERE ts < $c", ("$c", cutoff));
        Exec(conn, tx, "DELETE FROM scans WHERE started_at < $c", ("$c", cutoff));
        tx.Commit();
    }

    /// <summary>Per-hour counts of readings and 'up' readings for one device, oldest first: recent raw readings plus the
    /// hourly rollups of older ones. Hours at or after <paramref name="beforeTs"/> (the hour still in progress) are left out.</summary>
    public IReadOnlyList<HourObservation> GetHourlyPresence(long deviceId, long beforeTs)
    {
        using var conn = Open();
        return Query(conn,
            @"SELECT h, SUM(n), SUM(up) FROM (
                  SELECT ts/3600*3600 AS h, COUNT(*) AS n, SUM(status='up') AS up
                  FROM readings WHERE device_id=$d AND ts < $b GROUP BY h
                  UNION ALL
                  SELECT hour_start, samples, up_samples FROM readings_hourly WHERE device_id=$d AND hour_start < $b
              ) GROUP BY h ORDER BY h",
            r => new HourObservation(r.GetInt64(0), (int)r.GetInt64(1), (int)r.GetInt64(2)),
            ("$d", deviceId), ("$b", beforeTs));
    }

    // ---- settings and research export ----------------------------------------------------------

    public string? GetSetting(string key)
    {
        using var conn = Open();
        return Query(conn, "SELECT value FROM settings WHERE key=$k", r => r.GetString(0), ("$k", key)).FirstOrDefault();
    }

    public void SetSetting(string key, string value)
    {
        using var conn = Open();
        Exec(conn, null, "INSERT INTO settings(key, value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            ("$k", key), ("$v", value));
    }

    public IReadOnlyList<ExportDevice> GetExportDevices()
    {
        using var conn = Open();
        return Query(conn, "SELECT id, device_key, network_id, is_randomized_mac, first_seen FROM devices ORDER BY id",
            r => new ExportDevice(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3) != 0, r.GetInt64(4)));
    }

    public IReadOnlyList<ExportNetwork> GetExportNetworks()
    {
        using var conn = Open();
        return Query(conn,
            @"SELECT d.network_id, MIN(d.first_seen), MAX(d.last_seen),
                     (SELECT s.link_type FROM scans s WHERE s.network_id = d.network_id AND s.link_type IS NOT NULL
                      ORDER BY s.started_at DESC LIMIT 1)
              FROM devices d WHERE d.network_id IS NOT NULL GROUP BY d.network_id ORDER BY MIN(d.first_seen)",
            r => new ExportNetwork(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3)));
    }

    /// <summary>Raw readings in a time range, grouped by device then time, streamed so a large history is never held in memory.</summary>
    public IEnumerable<RawReading> StreamReadings(long from, long to)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT device_id, ts, status, latency_ms, loss_pct FROM readings WHERE ts >= $f AND ts < $t ORDER BY device_id, ts";
        cmd.Parameters.AddWithValue("$f", from);
        cmd.Parameters.AddWithValue("$t", to);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            yield return new RawReading(r.GetInt64(0), r.GetInt64(1), r.GetString(2), NullableDouble(r, 3), NullableDouble(r, 4));
    }

    public IEnumerable<HourlyRow> StreamHourlyRows(long from, long to)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT device_id, hour_start, samples, up_samples, avg_latency_ms, max_latency_ms, avg_loss_pct
                            FROM readings_hourly WHERE hour_start >= $f AND hour_start < $t ORDER BY device_id, hour_start";
        cmd.Parameters.AddWithValue("$f", from);
        cmd.Parameters.AddWithValue("$t", to);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            yield return new HourlyRow(r.GetInt64(0), r.GetInt64(1), (int)r.GetInt64(2), (int)r.GetInt64(3),
                NullableDouble(r, 4), NullableDouble(r, 5), NullableDouble(r, 6));
    }

    public IReadOnlyList<ExportEvent> GetExportEvents(long from)
    {
        using var conn = Open();
        return Query(conn, "SELECT device_id, ts, type, duration_s FROM events WHERE ts >= $f ORDER BY ts",
            r => new ExportEvent(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3)), ("$f", from));
    }

    public IReadOnlyList<ExportAlert> GetExportAlerts(long from)
    {
        using var conn = Open();
        return Query(conn, "SELECT device_id, ts, kind, risk_score, risk_level, verdict FROM predictions WHERE ts >= $f ORDER BY ts",
            r => new ExportAlert(r.IsDBNull(0) ? null : r.GetInt64(0), r.GetInt64(1), r.GetString(2), NullableDouble(r, 3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)), ("$f", from));
    }

    /// <summary>How many 5-minute rows, hourly rows, events and alerts an export of this range would contain.</summary>
    public (long Series, long Hourly, long Events, long Alerts) CountExportRows(long from, long to)
    {
        using var conn = Open();
        long One(string sql, params (string, object?)[] ps) => Query(conn, sql, r => r.GetInt64(0), ps).First();
        return (
            One("SELECT COUNT(*) FROM (SELECT 1 FROM readings WHERE ts >= $f AND ts < $t GROUP BY device_id, ts/300)", ("$f", from), ("$t", to)),
            One("SELECT COUNT(*) FROM readings_hourly WHERE hour_start >= $f AND hour_start < $t", ("$f", from), ("$t", to)),
            One("SELECT COUNT(*) FROM events WHERE ts >= $f", ("$f", from)),
            One("SELECT COUNT(*) FROM predictions WHERE ts >= $f", ("$f", from)));
    }

    public IReadOnlyList<DeviceDto> GetDevices()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT id, mac, ip, label, current_status, status_since, last_seen, is_randomized_mac, network_id FROM devices ORDER BY ip";
        using var r = cmd.ExecuteReader();
        var list = new List<DeviceDto>();
        while (r.Read())
            list.Add(new DeviceDto(
                r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4),
                r.GetInt64(5), r.GetInt64(6), r.GetInt32(7) == 1, r.IsDBNull(8) ? null : r.GetString(8)));
        return list;
    }


    public SummaryDto GetSummary()
    {
        using var conn = Open();

        var dev = Query(conn,
            "SELECT COUNT(*), COALESCE(SUM(current_status='online'),0) FROM devices",
            r => (Total: (int)r.GetInt64(0), Online: (int)r.GetInt64(1))).First();

        var lastRows = Query(conn,
            "SELECT started_at, finished_at, hosts_up FROM scans ORDER BY id DESC LIMIT 1",
            r => (At: r.GetInt64(0), Dur: r.GetInt64(1) - r.GetInt64(0), Up: (int)r.GetInt64(2)));
        bool hasLast = lastRows.Count > 0;
        var last = hasLast ? lastRows[0] : (At: 0L, Dur: 0L, Up: 0);

        var counts = Query(conn,
            "SELECT (SELECT COUNT(*) FROM scans), (SELECT COUNT(*) FROM readings)",
            r => (Scans: r.GetInt64(0), Readings: r.GetInt64(1))).First();

        return new SummaryDto(
            dev.Total, dev.Online, dev.Total - dev.Online,
            hasLast ? last.At : null, hasLast ? last.Dur : null, last.Up,
            counts.Scans, counts.Readings);
    }

    /// <summary>Readings for one device over the last N hours, oldest first. If more than the cap exist,
    /// the newest are kept.</summary>
    public IReadOnlyList<ReadingDto> GetHistory(long deviceId, int hours, int limit = 5000)
    {
        long since = DateTimeOffset.UtcNow.AddHours(-hours).ToUnixTimeSeconds();
        using var conn = Open();
        return Query(conn,
            @"SELECT ts, status, latency_ms, loss_pct, http_open, https_open, dns_open FROM (
                  SELECT ts, status, latency_ms, loss_pct, http_open, https_open, dns_open
                  FROM readings WHERE device_id=$d AND ts>=$s ORDER BY ts DESC LIMIT $l
              ) ORDER BY ts",
            r => new ReadingDto(
                r.GetInt64(0), r.GetString(1), NullableDouble(r, 2), NullableDouble(r, 3),
                NullableBool(r, 4), NullableBool(r, 5), NullableBool(r, 6)),
            ("$d", deviceId), ("$s", since), ("$l", limit));
    }

    /// <summary>Most recent state-change events, newest first; optionally for a single device.</summary>
    public IReadOnlyList<EventDto> GetEvents(int limit, long? deviceId)
    {
        using var conn = Open();
        var where = deviceId is null ? "" : "WHERE e.device_id=$d";
        return Query(conn,
            $@"SELECT e.id, e.device_id, COALESCE(d.label, d.ip), d.ip, e.ts, e.type, e.duration_s, e.details
               FROM events e JOIN devices d ON d.id = e.device_id {where}
               ORDER BY e.ts DESC, e.id DESC LIMIT $l",
            r => new EventDto(
                r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetString(7)),
            deviceId is null
                ? new (string, object?)[] { ("$l", limit) }
                : new (string, object?)[] { ("$l", limit), ("$d", deviceId) });
    }

    /// <summary>Test helper: appends synthetic 'up' readings for a device, ending at <paramref name="lastTs"/>,
    /// and bumps the device's last-seen so the detector treats it as seen. Returns false if the device or any scan is missing.</summary>
    public bool InsertSyntheticReadings(long deviceId, long lastTs, IReadOnlyList<double> latencies)
    {
        using var conn = Open();
        long? scanId = Query(conn, "SELECT MAX(id) FROM scans",
            r => r.IsDBNull(0) ? (long?)null : r.GetInt64(0)).FirstOrDefault();
        bool exists = Query(conn, "SELECT 1 FROM devices WHERE id=$d", r => r.GetInt64(0), ("$d", deviceId)).Count > 0;
        if (scanId is null || !exists) return false;

        using var tx = conn.BeginTransaction();
        for (int i = 0; i < latencies.Count; i++)
        {
            long ts = lastTs - (latencies.Count - 1 - i);
            Exec(conn, tx,
                @"INSERT INTO readings(scan_id, device_id, ts, status, latency_ms, pings_sent, pings_ok, loss_pct)
                  VALUES($sc,$d,$ts,'up',$lat,3,3,0)",
                ("$sc", scanId), ("$d", deviceId), ("$ts", ts), ("$lat", latencies[i]));
        }
        Exec(conn, tx, "UPDATE devices SET last_seen=$ts WHERE id=$d AND last_seen < $ts", ("$ts", lastTs), ("$d", deviceId));
        tx.Commit();
        return true;
    }

    public void InsertPrediction(long? deviceId, long ts, string kind, double? score, string? level, string? detailsJson)
    {
        using var conn = Open();
        Exec(conn, null,
            @"INSERT INTO predictions(device_id, ts, kind, risk_score, risk_level, details_json)
              VALUES($d,$ts,$k,$s,$l,$j)",
            ("$d", deviceId), ("$ts", ts), ("$k", kind), ("$s", score), ("$l", level), ("$j", detailsJson));
    }

    /// <summary>True if an alert of this kind already exists for the device since the given time (cooldown check).</summary>
    public bool HasRecentPrediction(long deviceId, string kind, long sinceTs)
    {
        using var conn = Open();
        return Query(conn,
            "SELECT 1 FROM predictions WHERE device_id=$d AND kind=$k AND ts>=$s LIMIT 1",
            r => r.GetInt64(0),
            ("$d", deviceId), ("$k", kind), ("$s", sinceTs)).Count > 0;
    }

    public IReadOnlyList<PredictionDto> GetPredictions(int limit, long? deviceId)
    {
        using var conn = Open();
        var where = deviceId is null ? "" : "WHERE p.device_id=$d";
        return Query(conn,
            $@"SELECT p.id, p.device_id, COALESCE(d.label, d.ip), p.ts, p.kind, p.risk_score, p.risk_level,
                      p.details_json, p.acknowledged
               FROM predictions p LEFT JOIN devices d ON d.id = p.device_id {where}
               ORDER BY p.ts DESC, p.id DESC LIMIT $l",
            r => new PredictionDto(
                r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.GetInt64(3), r.GetString(4), NullableDouble(r, 5),
                r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetInt64(8) != 0),
            deviceId is null
                ? new (string, object?)[] { ("$l", limit) }
                : new (string, object?)[] { ("$l", limit), ("$d", deviceId) });
    }

    // ---- helpers -----------------------------------------------------------------------------

    // Locally-administered bit (0x02 in the first octet) marks randomised/private MACs.
    /// <summary>Key for a device whose MAC could not be read. It includes the network, because the same address on two
    /// different networks is two different devices.</summary>
    private static string PlaceholderKey(string networkId, string ip) => $"ip:{networkId}|{ip}";

    private static long? ScalarNullableLong(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object? Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToInt64(result);
    }

    private static bool IsRandomized(string? mac) =>
        mac is { Length: >= 2 } && (Convert.ToInt32(mac[..2], 16) & 0x02) != 0;

    private static void LogEvent(SqliteConnection c, SqliteTransaction tx, long deviceId, long ts,
        string type, long? durationS, string? details) =>
        Exec(c, tx,
            "INSERT INTO events(device_id, ts, type, duration_s, details) VALUES($d,$ts,$t,$dur,$det)",
            ("$d", deviceId), ("$ts", ts), ("$t", type), ("$dur", durationS), ("$det", details));

    /// <summary>Folds a placeholder device into the real one. Readings move across (skipping any that would duplicate a
    /// timestamp the real device already has). The placeholder's events and alerts are discarded, because outages that
    /// were only "we lost track of this device" are not real outages.</summary>
    private static void MergeDevice(SqliteConnection c, SqliteTransaction tx, long keepId, long dropId)
    {
        Exec(c, tx, "DELETE FROM readings WHERE device_id=$drop AND ts IN (SELECT ts FROM readings WHERE device_id=$keep)",
            ("$drop", dropId), ("$keep", keepId));
        Exec(c, tx, "UPDATE readings SET device_id=$keep WHERE device_id=$drop", ("$keep", keepId), ("$drop", dropId));
        Exec(c, tx, "DELETE FROM events WHERE device_id=$drop", ("$drop", dropId));
        Exec(c, tx, "DELETE FROM predictions WHERE device_id=$drop", ("$drop", dropId));
        Exec(c, tx, "DELETE FROM readings_hourly WHERE device_id=$drop", ("$drop", dropId));
        Exec(c, tx, "DELETE FROM devices WHERE id=$drop", ("$drop", dropId));
    }

    private static Dictionary<string, DeviceRow> LoadDevices(SqliteConnection c, SqliteTransaction tx)
    {
        var map = new Dictionary<string, DeviceRow>();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id, device_key, current_status, miss_count, last_seen, status_since, ip, network_id FROM devices";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            map[r.GetString(1)] = new DeviceRow(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt64(4), r.GetInt64(5), r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7));
        return map;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        Exec(c, null, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
        return c;
    }

    private static int Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    private static long InsertId(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] ps)
    {
        Exec(c, tx, sql, ps);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT last_insert_rowid()";
        return (long)cmd.ExecuteScalar()!;
    }

    private static List<T> Query<T>(SqliteConnection c, string sql, Func<SqliteDataReader, T> map,
        params (string Name, object? Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    private static double? NullableDouble(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
    private static bool? NullableBool(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i) != 0;
}

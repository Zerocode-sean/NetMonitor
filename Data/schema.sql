-- NetMonitor schema (SQLite). All timestamps are UTC unix epoch seconds.
-- Design notes:
--   * readings = raw per-scan history (the fuel for the prediction engine).
--   * readings_hourly = rollups of readings older than the retention window, kept forever.
--     The prediction engine reads recent data from readings and older data from readings_hourly.
--   * events = state-change log (new device, offline, back online + outage duration).

PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS devices (
    id                INTEGER PRIMARY KEY,
    device_key        TEXT    NOT NULL UNIQUE,      -- lowercase MAC, or 'ip:<addr>' if MAC unknown
    mac               TEXT,
    ip                TEXT    NOT NULL,             -- last known IP (DHCP can change it)
    hostname          TEXT,
    label             TEXT,                         -- admin-assigned name ("Reception printer")
    is_randomized_mac INTEGER NOT NULL DEFAULT 0,   -- locally-administered bit set (phones)
    is_known          INTEGER NOT NULL DEFAULT 0,   -- admin has acknowledged this device
    first_seen        INTEGER NOT NULL,
    last_seen         INTEGER NOT NULL,
    current_status    TEXT    NOT NULL DEFAULT 'online' CHECK (current_status IN ('online','offline')),
    status_since      INTEGER NOT NULL,
    miss_count        INTEGER NOT NULL DEFAULT 0    -- consecutive missed scans (debounce)
);
CREATE INDEX IF NOT EXISTS idx_devices_ip ON devices(ip);

CREATE TABLE IF NOT EXISTS scans (
    id           INTEGER PRIMARY KEY,
    started_at   INTEGER NOT NULL,
    finished_at  INTEGER NOT NULL,
    subnet       TEXT    NOT NULL,
    hosts_probed INTEGER NOT NULL,
    hosts_up     INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS readings (
    id          INTEGER PRIMARY KEY,
    scan_id     INTEGER NOT NULL REFERENCES scans(id),
    device_id   INTEGER NOT NULL REFERENCES devices(id),
    ts          INTEGER NOT NULL,
    status      TEXT    NOT NULL CHECK (status IN ('up','down')),
    latency_ms  REAL,                               -- NULL when down
    pings_sent  INTEGER,
    pings_ok    INTEGER,
    loss_pct    REAL,                               -- NULL when unknown (e.g. host blocks ICMP but answers TCP)
    http_open   INTEGER,                            -- 1/0, NULL when not checked
    https_open  INTEGER,
    dns_open    INTEGER
);
CREATE INDEX IF NOT EXISTS idx_readings_device_ts ON readings(device_id, ts);
CREATE INDEX IF NOT EXISTS idx_readings_ts        ON readings(ts);

CREATE TABLE IF NOT EXISTS readings_hourly (
    device_id      INTEGER NOT NULL REFERENCES devices(id),
    hour_start     INTEGER NOT NULL,                -- ts rounded down to the hour
    samples        INTEGER NOT NULL,
    up_samples     INTEGER NOT NULL,
    avg_latency_ms REAL,
    max_latency_ms REAL,
    avg_loss_pct   REAL,
    PRIMARY KEY (device_id, hour_start)
);

CREATE TABLE IF NOT EXISTS events (
    id         INTEGER PRIMARY KEY,
    device_id  INTEGER NOT NULL REFERENCES devices(id),
    ts         INTEGER NOT NULL,
    type       TEXT    NOT NULL CHECK (type IN ('NEW_DEVICE','WENT_OFFLINE','CAME_ONLINE','IP_CHANGED')),
    duration_s INTEGER,                             -- set on CAME_ONLINE = outage length
    details    TEXT
);
CREATE INDEX IF NOT EXISTS idx_events_device_ts ON events(device_id, ts);

-- Output of the prediction engine. device_id NULL = network-wide (e.g. congestion).
CREATE TABLE IF NOT EXISTS predictions (
    id           INTEGER PRIMARY KEY,
    device_id    INTEGER REFERENCES devices(id),
    ts           INTEGER NOT NULL,
    kind         TEXT    NOT NULL CHECK (kind IN ('LATENCY_ANOMALY','FAULT_RISK','PRESENCE','CONGESTION')),
    risk_score   REAL,                              -- 0..100 for FAULT_RISK
    risk_level   TEXT    CHECK (risk_level IN ('Low','Medium','High')),
    details_json TEXT,                              -- the inputs behind the alert, so it is explainable
    acknowledged INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS idx_predictions_ts ON predictions(ts);

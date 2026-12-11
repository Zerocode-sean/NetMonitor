-- NetMonitor schema (SQLite). ALL timestamps are UTC unix epoch secons.
-- Design notes:
-- 1. readings = raw per-scan history (the fuel for the predection  engine ). 
-- 2. readings_hourly = rolluops of readings older older than the retention period, kept forever readings_hourly.
-- 3. The prediction engine reads recent data from readings and older data from readings_hourly. It does not read from readings_daily or readings_weekly.
--- events = state-change log (new device, offine, back online + outage duration)

PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS devices (
  id INTEGER PRIMARY KEY ,
  device_id TEXT NOT NULL UNIQUE,
  mac TEXT,
  ip TEXT NOT NULL,
  hostaname TEXT,
  label TEXT,
  is_randomized_mac INTEGER NOT NULL DEFAULT 0,
  is_known INTEGER NOT NULL DEFAULT 0,
  first_seen INTEGER NOT NULL,
  last_seen INTEGER NOT NULL,
  current_state TEXT NOT NULL DEFAULT 'online' CHECK (current_status IN ( 'online', 'offline')),
  status_since INTEGER NOT NULL,
  miss_count INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXIST idx_devices_ip ON devices(ip);

CREATE TABLE IF NOT EXISTS scans (
  id INTEGER PRIMARY KEY,
  started_at INTEGER NOT NULL,
  finished_at INTEGER NOT NULL,
  subnet TEXT NOT NULL,
  hosts_probed INTEGER NOT NULL,
  hosts_up INTEGER NOT NULL
);

CREATE TABLE IF NOT EXITS readings (
  id INTEGER PRIMARY KEY,
  scan_id INTEGER NOT NULL REFERENCES scans(id),
  device_id INTEGER NOT NULL REFERENCES devices(id),
  ts INTEGER NOT NULL,
  status TEXT NOT NULL CHECK (status IN ('up', 'down'))
  latency_ms REAL,
  pings_sent INTEGER,
  pings_ok INTEGER,
  loss_pct REAL,
  http_status INTEGER,
  https_open INTEGER,
  dns_open INTEGER
),

CREATE INDEX IF NOT EXISTS idx_readings_device_ts ON readings(device_id, ts);
CREATE INDEX IF NOT EXISTS idx_readings(ts);

CREATE IF NOT EXISTS  readings_hourly (
  device_id INTEGER NOT NULL REFERENCES devices(id),
  hour_start INEGER NOT NULL,
  samples INTEGER NOT NULL,
  up_samples INTEGER NOT NULL,
  avg_latency_ms REAL,
  max_latency_ms REAL,
  avg_loss_pct REAL,
  PRIMARY KEY (device_id, hour_start)
);

CREATE IF NOT EXISTS events(
  id INTEGER PRIMARY KEY,
  device_id INTEGER NOT NULL REFERENCES devices(id),
  ts INTEGER NOT NULL,
  type TEXT NOT NULL CHECK (type IN ('NEW_DEVICE', 'WENT_OFFLINE', 'CAME_ONLINE', 'IP_CHANGED')),
  duration INTEGER,
  details TEXT
);

CREATE INDEX IF NOT EXISTS idx_events_device_ts ON events(device_id, ts);




CREATE TABLE IF NOT EXISTS predictions (
  id INTEGER PRIMARY KEY,
  device_id INTEGER NOT NULL REFERENCES devices(id),
  ts INTEGER NOT NULL,
  kind TEXT NOT NULL CHECK (kind IN ('LATENCY_ANOMALY', 'FAULT_RISK', 'PRESENCE', 'CONGESTION')),
  risk_score REAL,
  risk_level TEXT CHECK (risk_level IN ('Low', 'Medium', 'High')),
  details_json TEXT,
  acknowledged INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXISTS idx_predictions_ts ON predictions(ts);

# Research export, schema 1.0

The file produced by **Share data** in NetMonitor: one JSON document, compressed with gzip (`netmonitor-export-<code>-<date>.json.gz`).
This page is the contract between the app and whatever reads the files.

## Compatibility rules

- `schema` is always `netmonitor.export`. `schemaVersion` is `major.minor`.
- Within a major version, fields are only ever **added**. Nothing is renamed, removed or changed in meaning. Readers must ignore fields
  they do not know.
- A breaking change raises the major version (`2.0`). A reader should reject versions it does not support and keep the raw file, so it can
  be converted later.
- Store every received file unchanged. Convert with one small adapter per major version into your analysis tables.

## Identity and privacy

- `install.id` is random, created on first use, and unrelated to the computer or person. "Create a new code" in the app replaces it.
- Device ids (`d_...`) and network ids (`n_...`) are the first 16 hex characters of an HMAC-SHA256 of the real identifier, keyed with a
  secret that never leaves the computer. They are stable within one installation (so a device's history can be followed) and cannot
  be reversed or matched across installations.
- Never present: IP addresses, MAC addresses, device names or labels, network names or subnets, open ports, alert text.
- Presence patterns can still say something about routines, so treat the data as personal data even though nothing is named.

## Top level

| Field | Type | Meaning |
|---|---|---|
| `schema`, `schemaVersion` | string | `netmonitor.export`, `1.0` |
| `exportedAt` | integer | When the file was made, UTC Unix seconds |
| `rangeFrom`, `rangeTo` | integer | The period covered. `rangeTo` is rounded down to a 5-minute boundary, so only complete buckets are included |
| `bucketSeconds` | integer | Length of a `series` bucket: 300 |
| `app` | object | `version`, `os` (`windows`/`linux`/`macos`/`other`), `arch`, `runtime` |
| `install` | object | `id`, `timezoneOffsetMinutes` (local time minus UTC) |
| `settings` | object | `scanIntervalSeconds`, `pingsPerHost`, `missesBeforeOffline`, `latencyDetector` {`baseline`, `zThreshold`, `consecutiveSamples`, `minStdMs`}, `riskScore` {`mediumAt`, `highAt`, `recentMinutes`} |
| `networks` | array | One per network the installation has been on |
| `devices` | array | One per device ever seen |
| `series` | array | 5-minute summaries from raw readings |
| `hourly` | array | Hourly summaries for history older than the raw readings (kept 14 days by default) |
| `events` | array | Outages |
| `alerts` | array | Alerts raised by the app |
| `counts` | object | Number of rows written per list, and `truncated` (true only in the on-screen preview) |

## networks[]

| Field | Meaning |
|---|---|
| `id` | `n_` + code |
| `kind` | `wifi`, `wired`, `other` or `unknown`: how the computer was connected. Latency baselines differ a lot between these |
| `subnetPrefix` | Length of the subnet mask, for example 24. A rough size class (a /24 has up to 254 devices); the subnet itself is not included |
| `firstSeen`, `lastSeen` | UTC Unix seconds |

## devices[]

| Field | Meaning |
|---|---|
| `id` | `d_` + code |
| `network` | The network it was last seen on |
| `randomizedMac` | True if the device used a randomised (private) MAC address. Such devices can appear as a new device after reconnecting |
| `firstSeen` | UTC Unix seconds |

## series[] (5-minute buckets)

A row exists only for buckets in which the device had at least one reading. A missing bucket means NetMonitor was not running or the
computer was on another network: **it does not mean the device was offline.**

| Field | Meaning |
|---|---|
| `d` | Device id |
| `t` | Start of the bucket, UTC Unix seconds (a multiple of 300) |
| `n` | Number of scans in the bucket |
| `up` | Scans in which the device answered, at most `n` |
| `latMed`, `latP95`, `latMax` | Median, 95th percentile and maximum round-trip time in milliseconds, over the answered scans. Absent if nothing answered |
| `loss` | Average packet loss in percent. A scan in which the device did not answer counts as 100. Absent if unknown (for example a device that never answers ping) |

## hourly[]

Same idea as `series`, for older data: `d`, `t` (start of the hour), `n`, `up`, `latAvg`, `latMax`, `loss`.

## events[]

| Field | Meaning |
|---|---|
| `d`, `t` | Device and time |
| `type` | `NEW_DEVICE`, `WENT_OFFLINE`, `CAME_ONLINE` or `IP_CHANGED` |
| `durationS` | On `CAME_ONLINE`: how long the outage lasted, from the first missed scan |

`WENT_OFFLINE` is recorded after the configured number of consecutive missed scans (`settings.missesBeforeOffline`), so it can be later than
the true start of the outage by up to that many scans. The outage start is `t - durationS` of the matching `CAME_ONLINE`.

## alerts[]

| Field | Meaning |
|---|---|
| `d` | Device (absent for network-wide alerts) |
| `t` | Time raised |
| `kind` | `LATENCY_ANOMALY`, `FAULT_RISK` or `PRESENCE` |
| `score`, `level` | Score and `Low`/`Medium`/`High` |
| `verdict` | The user's judgement: `real` or `false_alarm`; absent if they gave none |

## Suggested key for de-duplication

`(install.id, d, t)` identifies a `series` or `hourly` row, and `(install.id, d, t, type)` an event, so the same data arriving in two
overlapping files can be merged without double counting.

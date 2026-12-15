# NetMonitor

A free, lightweight web app that automatically discovers devices on a local network, tracks whether they are
online, and stores their history so faults can be predicted before they cause an outage.


## Requirements

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Git
- Windows or Linux (macOS should work but is untested)
- Permission to scan the network you point it at. Only scan networks you own or administer.

## Quick start

```bash
git clone https://github.com/Zerocode-sean/NetMonitor.git
cd NetMonitor
dotnet build
dotnet run 
```

1. The default `Scanner:Subnet` is `auto`, which scans the network you are connected to. To scan a specific network instead, set it in `appsettings.json` (see "Finding your subnet").
2. Run:

```bash
dotnet run
```

3. Open <http://localhost:5080/> for the status page, or <http://localhost:5080/api/devices> for raw JSON.

The first scan takes about 10 seconds. A `netmonitor.db` file is created next to the project and holds all history.
Stop the app with `Ctrl+C`.

### Finding your subnet

- Windows: run `ipconfig`, find the active adapter, and note its IPv4 address and subnet mask.
- Linux: run `ip -4 addr`.

If your address is `192.168.1.25` with mask `255.255.255.0`, the subnet is `192.168.1.0/24`.
Prefixes from `/22` to `/30` are accepted, which keeps a scan bounded (at most about 1,000 addresses).

## Configuration

All settings live under `Scanner` in `appsettings.json`.
The clone will contain the ***appsettings.json*** file update it with your subnet found on **Finding your subnet section above**


Latency anomaly detection is tuned by an optional `Analysis` section. Every value has a default, so the section can be left out however for you to run fault injection, you  will need to have the `Analysis` section as below :

### Analysis Settings For Fault Injection On Appsettings.json

```

"Analysis":{
    "ConsecutiveSamples": 3,
    "MinStdMs": 0.5,
    "RelativeStdFloor": 0.05,
    "AllowFaultInjection": true
  }

```


### Appsettings.json And What Each Configurations  Mean

| Setting | Default | Meaning |
|---|---|---|
| `Baseline` | `median` | How "normal" is estimated: `median` (median and median absolute deviation, robust to outliers) or `ewma` (smoothed mean and variance) |
| `BaselineWindow` | `200` | Readings used for the median baseline |
| `Alpha` | `0.1` | EWMA smoothing (only used when `Baseline` is `ewma`): higher adapts faster to a new normal |
| `ZThreshold` | `3.0` | Standard deviations above baseline that count as abnormal |
| `ConsecutiveSamples` | `3` | Abnormal readings in a row needed before alerting |
| `MinBaselineSamples` | `30` | Readings needed before a device is analysed |
| `HistoryHours` | `24` | How much history forms the baseline |
| `MinStdMs` | `1.0` | Smallest standard deviation used (ignores trivial changes on steady links) |
| `RelativeStdFloor` | `0.15` | Standard deviation is never below this fraction of the mean |
| `CooldownMinutes` | `10` | Minimum time between alerts for the same device |

The web server address is set by `Urls` in the same file. It defaults to `http://0.0.0.0:5080`, which makes the
dashboard reachable from other machines on the network and has no login. For local-only access use
`http://127.0.0.1:5080`.

## API

| Endpoint | Returns |
|---|---|
| `GET /api/summary` | Device counts, last scan time, scan and reading totals |
| `GET /api/devices` | Every known device with status, IP, MAC, and last-seen time |
| `GET /api/devices/{id}/history?hours=24` | Readings for one device (latency, loss, open ports), up to 336 hours |
| `GET /api/events?limit=50&deviceId=` | New-device, went-offline, and came-online log, including outage length 

 `GET /api/devices/{id}/analysis`  What the latency detector currently sees for one device: readings so far, baseline, z-scores, and why it did or did not alert 


`GET /api/predictions?limit=50&deviceId=`  Alerts with risk level, score, and the inputs that triggered them 

**All timestamps are UTC Unix seconds**.

## How it works

Each scan cycle:

1. Sweeps every address in the subnet with ICMP pings plus TCP connection checks. A host counts as up if it answers
   either one. A refused TCP connection also proves the host is alive.
2. Reads the operating system's ARP table to learn each device's MAC address.
3. Saves one reading per device (latency, loss, open ports) and logs state changes as events.
4. Marks a device offline only after `MissesBeforeOffline` consecutive misses, so one dropped scan is not an outage.
5. Runs the latency anomaly detector: it estimates what is normal for each device from its recent history (median and median
   absolute deviation, so bursts of extreme values do not skew it) and raises an alert when the newest readings are all well above it. The alert stores its inputs (baseline, readings, z-scores) so it can be explained.

The machine running NetMonitor is excluded from scanning, because it always answers its own pings and would never
show as offline.


## Evaluating the detector

```bash
dotnet run -- --evaluate
```

This replays synthetic latency traces with known injected faults (steps of 3x, 5x, 10x and a gradual ramp, plus isolated
one-scan spikes that must not trigger alerts) through the same detector code the app uses, and prints recall,
precision, false alarms per day and detection delay. A second table sweeps the z-threshold and consecutive-reading
settings to show the trade-off between sensitivity and false alarms. Results are also written to `evaluation.csv`.
Traces use a fixed seed, so the numbers are repeatable.

To check the whole chain end to end (readings, detector, alert, API, status page), set
`"AllowFaultInjection": true` under `Analysis`, restart, and send a POST. On Windows PowerShell:

```powershell
Invoke-RestMethod -Method Post http://localhost:5080/api/devices/1/inject-latency
```

It adds a burst of high-latency readings to that device and runs the detector immediately; the response says how many
alerts were raised, and an alert should appear on the status page. Turn the flag off again afterwards, because the API has
no login and the test writes synthetic data into the history.

If an alert you expected does not appear, open `/api/devices/{id}/analysis`. It shows how many readings the detector
has, the baseline, the latest z-scores, and the reason it did not alert.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `type or namespace 'Data' does not exist` | `Data/Store.cs` is missing from the project folder. Restore it from the repo. |
| `Could not find ... Data\schema.sql` | `NetMonitor.csproj` must contain the `<None Update="Data\schema.sql">` copy block. Run `dotnet clean` then `dotnet run`. |
| `SQLite Error 1: no such table` | The database was created from an older schema. Stop the app, delete `netmonitor.db*`, and run again. |
| Browser shows 404 at `/` | Use `http://localhost:5080/` (status page) or an `/api/...` URL. The `wwwroot` folder must exist. |
| Hundreds of devices, flipping online and offline | The scanner is not on the network being scanned, for example a phone hotspot that changed subnet. Use `Subnet: "auto"`, then delete `netmonitor.db*` to clear old entries. |
| Few or no devices found | Wrong `Subnet`, or devices block ping. Check `ipconfig`, and add more `Ports`. Phones often stay hidden. |
| A phone shows up as a new device | Phones use random MAC addresses that can change. Known limitation (see below). |
| Device never goes offline | Wait at least `IntervalSeconds x MissesBeforeOffline`, plus one scan. |

## Known limitations

- Devices are identified by MAC address. Phones with randomised MACs may appear as new devices after reconnecting.
- ICMP and TCP probes cannot see devices behind firewalls that drop all traffic.
- Latency includes a little local timing overhead (sub-millisecond), so compare values over time, not against other tools.
- The anomaly detector ignores small absolute changes (see `MinStdMs`), by design.
- Only one subnet is scanned.

## Roadmap

- ✅ Sub-millisecond latency timing
- ✅ Latency anomaly detection (median/MAD and EWMA baselines, z-score)
- ✅ Fault-risk score (loss, flapping, latency trend, recent downtime)
- [ ] Presence forecast and congestion warning
- [ ] Fault-injection tests and precision/recall/false-alarm evaluation
- [ ] Dashboard charts and alert view
- [ ] Better handling of randomised MACs

## Development

- CI (`.github/workflows/ci.yml`) restores and builds on every push and pull request to `main`.
- CodeQL (`codeql.yml`) scans for security issues. It is free on public repositories and needs GitHub Advanced
  Security on private ones.
- Branch from `main`, use short-lived `feature/<name>` branches, open a pull request, and get one review before merging.
 |
|---|---|
| Device discovery (ICMP ping, TCP port checks, ARP MAC lookup) | Working |
| Status tracking with offline debounce | Working |
| History storage (SQLite) with hourly rollups | Working |
| REST API and live status page | Working |
| Latency anomaly detection (robust median baseline + z-score) with explainable alerts | Working |
| Fault-risk score, presence forecast, congestion warning | Planned |
| Full dashboard UI with charts | Planned |


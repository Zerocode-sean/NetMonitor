# NetMonitor

A free, lightweight web app that automatically discovers devices on a local network, tracks whether they are
online, and stores their history so faults can be predicted before they cause an outage.


## Status

| Area | State |
|---|---|
| Device discovery (ICMP ping, TCP port checks, ARP MAC lookup) | Working |
| Status tracking with offline debounce | Working |
| History storage (SQLite) with hourly rollups | Working |
| REST API and live status page | Working |
| Prediction engine (latency anomaly, fault-risk score, presence forecast, congestion) | Planned |
| Alerts and full dashboard UI | Planned |

## Requirements

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Git
- Windows or Linux (macOS should work but is untested)
- Permission to scan the network you point it at. Only scan networks you own or administer.

## Quick start

```bash
git clone <your-repo-url>
cd NetMonitor
```

1. Open `appsettings.json` and set `Scanner:Subnet` to your network (see "Finding your subnet").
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

| Setting | Default | Meaning |
|---|---|---|
| `Subnet` | `192.168.1.0/24` | Network to scan, in CIDR form |
| `IntervalSeconds` | `60` | Time between scans (use 15 while testing) |
| `PingsPerHost` | `3` | Pings per host per scan, used to measure packet loss |
| `PingTimeoutMs` | `1000` | Wait per ping |
| `PortTimeoutMs` | `500` | Wait per TCP port check |
| `Ports` | `[80, 443, 53]` | TCP ports probed; add `135, 139, 445` (Windows) or `22` (Linux, routers) to find hosts that block ping |
| `MaxParallelism` | `64` | Hosts probed at the same time |
| `MissesBeforeOffline` | `2` | Consecutive missed scans before a device is marked offline |
| `RawRetentionDays` | `14` | Raw readings older than this are rolled into hourly summaries and deleted |
| `DbPath` | `netmonitor.db` | SQLite file location |

The web server address is set by `Urls` in the same file. It defaults to `http://0.0.0.0:5080`, which makes the
dashboard reachable from other machines on the network and has no login. For local-only access use
`http://127.0.0.1:5080`.

## API

| Endpoint | Returns |
|---|---|
| `GET /api/summary` | Device counts, last scan time, scan and reading totals |
| `GET /api/devices` | Every known device with status, IP, MAC, and last-seen time |
| `GET /api/devices/{id}/history?hours=24` | Readings for one device (latency, loss, open ports), up to 336 hours |
| `GET /api/events?limit=50&deviceId=` | New-device, went-offline, and came-online log, including outage length |

All timestamps are UTC Unix seconds.

## How it works

Each scan cycle:

1. Sweeps every address in the subnet with ICMP pings plus TCP connection checks. A host counts as up if it answers
   either one. A refused TCP connection also proves the host is alive.
2. Reads the operating system's ARP table to learn each device's MAC address.
3. Saves one reading per device (latency, loss, open ports) and logs state changes as events.
4. Marks a device offline only after `MissesBeforeOffline` consecutive misses, so one dropped scan is not an outage.

The machine running NetMonitor is excluded from scanning, because it always answers its own pings and would never
show as offline.

## Project layout

```
Program.cs              web host and API routes
Models.cs               settings and shared records
Scanner/
  ScannerWorker.cs      background loop that runs a scan every interval
  Probes.cs             ping, TCP port check, ARP reader, subnet enumerator
Data/
  Store.cs              all SQLite reads and writes
  schema.sql            tables (copied next to the built app)
wwwroot/index.html      live status page
.github/workflows/      CI build and CodeQL scan
```

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `type or namespace 'Data' does not exist` | `Data/Store.cs` is missing from the project folder. Restore it from the repo. |
| `Could not find ... Data\schema.sql` | `NetMonitor.csproj` must contain the `<None Update="Data\schema.sql">` copy block. Run `dotnet clean` then `dotnet run`. |
| `SQLite Error 1: no such table` | The database was created from an older schema. Stop the app, delete `netmonitor.db*`, and run again. |
| Browser shows 404 at `/` | Use `http://localhost:5080/` (status page) or an `/api/...` URL. The `wwwroot` folder must exist. |
| Few or no devices found | Wrong `Subnet`, or devices block ping. Check `ipconfig`, and add more `Ports`. Phones often stay hidden. |
| A phone shows up as a new device | Phones use random MAC addresses that can change. Known limitation (see below). |
| Device never goes offline | Wait at least `IntervalSeconds x MissesBeforeOffline`, plus one scan. |

## Known limitations

- Devices are identified by MAC address. Phones with randomised MACs may appear as new devices after reconnecting.
- ICMP and TCP probes cannot see devices behind firewalls that drop all traffic.
- Ping latency is currently reported in whole milliseconds, which is too coarse for anomaly detection on a wired LAN.
- Only one subnet is scanned.

## Roadmap

- [ ] Sub-millisecond latency timing
- [ ] Prediction engine: EWMA and z-score latency anomalies, fault-risk score, presence forecast, congestion warning
- [ ] Fault-injection tests and precision/recall/false-alarm evaluation
- [ ] Dashboard charts and alert view
- [ ] Better handling of randomised MACs

## Development

- CI (`.github/workflows/ci.yml`) restores and builds on every push and pull request to `main`.
- CodeQL (`codeql.yml`) scans for security issues. It is free on public repositories and needs GitHub Advanced
  Security on private ones.
- Branch from `main`, use short-lived `feature/<name>` branches, open a pull request, and get one review before merging.

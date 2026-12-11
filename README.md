# NetMonitor

Free, web-based LAN discovery, status monitoring and predictive fault detection for small
networks (diploma project, Technical University of Kenya).

## Stack
C# / .NET 8, ASP.NET Core, SQLite (Microsoft.Data.Sqlite), HTML/CSS/JS dashboard (planned), ML.NET (planned).

## Layout
- `Scanner/` ICMP ping, TCP port checks, ARP reader, background scan worker
- `Data/` SQLite schema and data access (`Store`)
- `Models.cs` options and shared records
- `appsettings.json` subnet, interval, ports, retention

## Run
1. Set `Scanner:Subnet` in `appsettings.json` (only scan networks you have permission to scan).
2. `dotnet run`
3. Open `http://localhost:5080/api/devices`

## Status
- [x] Scanner service and SQLite schema
- [ ] Dashboard API and UI
- [ ] Prediction engine (latency anomaly, fault-risk score, presence forecast, congestion warning)
- [ ] Fault-injection tests and evaluation

## Contributing
Branch from `main`, use short-lived feature branches (`feature/<name>`), open a pull request, and have one teammate review before merging.

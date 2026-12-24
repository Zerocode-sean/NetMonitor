## NetMonitor v0.2.0

NetMonitor v0.2.0 adds network-aware monitoring and optional, privacy-preserving research exports.

### Downloads

- **Windows x64:** NetMonitor-win-x64.zip
- **Linux x64:** NetMonitor-linux-x64.zip

Both packages are self-contained and include the .NET runtime.

### Highlights

- Separates devices and monitoring state across different networks.
- Clearly marks devices last seen on other networks instead of reporting false outages.
- Detects the active Wi-Fi or wired connection.
- Adds database migrations for existing v0.1.0 installations.
- Adds optional research export consent, previews, pseudonymised device codes, and gzip downloads.
- Restricts the web application to loopback access and protects research actions.
- Includes automated identity and export privacy checks.

### Upgrade notes

- Existing databases are migrated automatically when the application starts.
- The web dashboard listens on `127.0.0.1:5080` instead of all network interfaces.
- Research sharing remains disabled until a valid contact email is configured in `appsettings.json`.

### Platform validation

- Windows x64 and Linux x64 packages are built and packaged through GitHub Actions.
- Release packages include the database schema and web dashboard assets.

### Requirements

- Windows 10/11 x64 or compatible Windows x64.
- Linux x64.
- Network access for monitoring.

Default dashboard address: http://localhost:5080

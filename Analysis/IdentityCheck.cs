using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using NetMonitor.Data;

namespace NetMonitor.Analysis;

/// <summary>
/// Scripted checks of device identity, run with:  dotnet run -- --check-identity
/// Each case feeds a few scans to a throwaway database and checks how many devices come out. No network is touched.
/// </summary>
public static class IdentityCheck
{
    private const string Mac1 = "aa:bb:cc:00:00:01";
    private const string Mac2 = "aa:bb:cc:00:00:02";

    public static void Run()
    {
        int failures = 0;
        void Check(string name, bool ok, string detail)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}: {detail}");
            if (!ok) failures++;
        }

        long t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3 * 3600;   // recent enough for the history queries

        // 1. The OS gives no MAC for one scan: still one device, and no placeholder row.
        using (var db = new TempDb())
        {
            Scan(db.Store, t0, ("10.0.0.5", Mac1));
            Scan(db.Store, t0 + 60, ("10.0.0.5", null));
            Scan(db.Store, t0 + 120, ("10.0.0.5", Mac1));
            var d = db.Store.GetDevices();
            Check("missing MAC for one scan", d.Count == 1 && d[0].Mac == Mac1, $"{d.Count} device(s)");
        }

        // 2. The MAC changes (a phone re-randomising): same device, same history, new MAC.
        using (var db = new TempDb())
        {
            Scan(db.Store, t0, ("10.0.0.5", Mac1));
            long id = db.Store.GetDevices()[0].Id;
            Scan(db.Store, t0 + 60, ("10.0.0.5", Mac2));
            var d = db.Store.GetDevices();
            int readings = db.Store.GetHistory(id, 6).Count;
            Check("MAC changed at the same address",
                d.Count == 1 && d[0].Id == id && d[0].Mac == Mac2 && readings == 2,
                $"{d.Count} device(s), mac {d[0].Mac}, {readings} readings kept");
        }

        // 3. A long gap before a different MAC appears at the same address: a different device may now hold it.
        using (var db = new TempDb())
        {
            Scan(db.Store, t0, ("10.0.0.5", Mac1));
            Scan(db.Store, t0 + 3600, ("10.0.0.5", Mac2));
            var d = db.Store.GetDevices();
            Check("address reused after a long gap", d.Count == 2, $"{d.Count} device(s)");
        }

        // 4. A placeholder created after a long gap is folded into the real device once its MAC returns.
        using (var db = new TempDb())
        {
            Scan(db.Store, t0, ("10.0.0.8", Mac1));
            Scan(db.Store, t0 + 3600, ("10.0.0.8", null));     // too long a gap to match: becomes a placeholder
            int midway = db.Store.GetDevices().Count;
            Scan(db.Store, t0 + 3660, ("10.0.0.8", Mac1));     // real MAC back: placeholder merged away
            var d = db.Store.GetDevices();
            Check("placeholder merged when the MAC returns", midway == 2 && d.Count == 1 && d[0].Mac == Mac1,
                $"{midway} device(s) before, {d.Count} after");
        }

        // 5. A placeholder that is recent enough simply takes the MAC.
        using (var db = new TempDb())
        {
            Scan(db.Store, t0, ("10.0.0.9", null));
            Scan(db.Store, t0 + 60, ("10.0.0.9", Mac1));
            var d = db.Store.GetDevices();
            Check("placeholder adopts the MAC", d.Count == 1 && d[0].Mac == Mac1, $"{d.Count} device(s)");
        }

        // 6. Two different devices at different addresses stay separate.
        using (var db = new TempDb())
        {
            Scan(db.Store, t0, ("10.0.0.5", Mac1), ("10.0.0.6", Mac2));
            Scan(db.Store, t0 + 60, ("10.0.0.5", Mac1), ("10.0.0.6", Mac2));
            Check("two devices stay separate", db.Store.GetDevices().Count == 2, $"{db.Store.GetDevices().Count} device(s)");
        }

        // 7. Leaving a network is not an outage: its devices are left alone while this computer is elsewhere.
        using (var db = new TempDb())
        {
            ScanOn(db.Store, t0, NetA, ("10.0.0.5", Mac1), ("10.0.0.6", Mac2));
            ScanOn(db.Store, t0 + 60, NetA, ("10.0.0.5", Mac1), ("10.0.0.6", Mac2));
            for (int i = 0; i < 4; i++) ScanOn(db.Store, t0 + 3600 + i * 60, NetB, ("192.168.1.9", "aa:bb:cc:00:00:09"));
            int offline = db.Store.GetEvents(100, null).Count(e => e.Type == "WENT_OFFLINE");
            int down = db.Store.GetHistory(db.Store.GetDevices().First(d => d.Mac == Mac1).Id, 6).Count(r => r.Status == "down");
            Check("leaving a network causes no outages", offline == 0 && down == 0, $"{offline} outage event(s), {down} 'down' reading(s)");
        }

        // 8. Back on the first network after a long time away: the missing device goes offline, and its outage starts when
        //    watching resumed, not hours earlier.
        using (var db = new TempDb())
        {
            ScanOn(db.Store, t0, NetA, ("10.0.0.5", Mac1), ("10.0.0.6", Mac2));
            ScanOn(db.Store, t0 + 60, NetA, ("10.0.0.5", Mac1), ("10.0.0.6", Mac2));
            ScanOn(db.Store, t0 + 3600, NetB, ("192.168.1.9", "aa:bb:cc:00:00:09"));
            ScanOn(db.Store, t0 + 7200, NetA, ("10.0.0.5", Mac1));
            ScanOn(db.Store, t0 + 7260, NetA, ("10.0.0.5", Mac1));
            var gone = db.Store.GetDevices().First(d => d.Mac == Mac2);
            Check("outage after a break starts when watching resumed", gone.Status == "offline" && gone.StatusSince == t0 + 7200,
                  $"{gone.Status}, outage began {gone.StatusSince - t0} s after the first scan (expected 7200)");
        }

        // 9. The same device (same MAC) on another network is the same device; the same address with no MAC on two
        //    networks is two devices.
        using (var db = new TempDb())
        {
            ScanOn(db.Store, t0, NetA, ("10.0.0.5", Mac1));
            ScanOn(db.Store, t0 + 3600, NetB, ("192.168.1.5", Mac1));
            var d = db.Store.GetDevices();
            Check("same MAC on another network is one device", d.Count == 1 && d[0].NetworkId == NetB, $"{d.Count} device(s)");
        }
        using (var db = new TempDb())
        {
            ScanOn(db.Store, t0, NetA, ("10.0.0.5", null));
            ScanOn(db.Store, t0 + 3600, NetB, ("10.0.0.5", null));
            Check("same address without a MAC on two networks is two devices", db.Store.GetDevices().Count == 2, $"{db.Store.GetDevices().Count} device(s)");
        }

        Console.WriteLine(failures == 0 ? "\nAll identity checks passed." : $"\n{failures} identity check(s) FAILED.");
        Environment.ExitCode = failures == 0 ? 0 : 1;
    }

    private const string NetA = "10.0.0.0/24|10.0.0.1", NetB = "192.168.1.0/24|192.168.1.1";

    private static void Scan(Store store, long ts, params (string Ip, string? Mac)[] hosts) => ScanOn(store, ts, NetA, hosts);

    private static void ScanOn(Store store, long ts, string networkId, params (string Ip, string? Mac)[] hosts)
    {
        var results = hosts.Select(h => new HostResult(h.Ip, 3, 3, 1.0, Array.Empty<PortResult>())).ToList();
        var arp = hosts.Where(h => h.Mac is not null).ToDictionary(h => h.Ip, h => h.Mac!);
        store.SaveScan(ts, ts + 5, "test", 254, results, arp, 2, networkId, 10);
    }

    /// <summary>A throwaway database that is deleted afterwards.</summary>
    private sealed class TempDb : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"netmonitor-check-{Guid.NewGuid():N}.db");
        public Store Store { get; }

        public TempDb()
        {
            Store = new Store(Options.Create(new ScannerOptions { DbPath = _path }));
            Store.Initialise();
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" })
            {
                try { File.Delete(f); } catch (IOException) { /* temp file; fine to leave behind */ }
            }
        }
    }
}

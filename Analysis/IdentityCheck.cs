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

        Console.WriteLine(failures == 0 ? "\nAll identity checks passed." : $"\n{failures} identity check(s) FAILED.");
        Environment.ExitCode = failures == 0 ? 0 : 1;
    }

    private static void Scan(Store store, long ts, params (string Ip, string? Mac)[] hosts)
    {
        var results = hosts.Select(h => new HostResult(h.Ip, 3, 3, 1.0, Array.Empty<PortResult>())).ToList();
        var arp = hosts.Where(h => h.Mac is not null).ToDictionary(h => h.Ip, h => h.Mac!);
        store.SaveScan(ts, ts + 5, "test", 254, results, arp, 2, 10);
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

using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using NetMonitor.Analysis;
using NetMonitor.Data;

namespace NetMonitor.Scanner;

public sealed class ScannerWorker(
    IOptions<ScannerOptions> options, Store store, LatencyAnalyzer analyzer, ILogger<ScannerWorker> log)
    : BackgroundService
{
    private readonly ScannerOptions _o = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        store.Initialise();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_o.IntervalSeconds));
        int cycle = 0;

        try
        {
            do
            {
                try
                {
                    await ScanOnceAsync(stop);
                    if (++cycle % 60 == 0) store.RollupAndPrune(_o.RawRetentionDays);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Scan failed; will retry next interval");
                }
            }
            while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task ScanOnceAsync(CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        // The machine running the scanner always answers its own pings, so it would never show
        // as offline and would hide real outages. Exclude this machine's own addresses.
        var self = LocalAddresses();
        var ips = SubnetEnumerator.Hosts(_o.Subnet).Where(ip => !self.Contains(ip.ToString())).ToList();
        var results = new ConcurrentBag<HostResult>();

        await Parallel.ForEachAsync(
            ips,
            new ParallelOptions { MaxDegreeOfParallelism = _o.MaxParallelism, CancellationToken = ct },
            async (ip, token) => results.Add(await HostProber.ProbeAsync(ip, _o, token)));

        // Read ARP after the sweep so the cache is warm for every host that answered.
        var arp = ArpReader.Read();
        var finished = DateTimeOffset.UtcNow;

        store.SaveScan(
            started.ToUnixTimeSeconds(), finished.ToUnixTimeSeconds(),
            _o.Subnet, ips.Count, results.ToList(), arp, _o.MissesBeforeOffline);

        // Look for abnormal latency now that this scan's readings are saved.
        int alerts = analyzer.Analyze(started.ToUnixTimeSeconds());
        if (alerts > 0) log.LogWarning("{Count} latency anomaly alert(s) raised", alerts);

        log.LogInformation("Scan done in {Sec:F1}s: {Up}/{Total} hosts up",
            (finished - started).TotalSeconds, results.Count(r => r.IsUp), ips.Count);
    }

    private static HashSet<string> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.Address.ToString())
            .ToHashSet();
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using NetMonitor.Analysis;
using NetMonitor.Data;

namespace NetMonitor.Scanner;

public sealed class ScannerWorker(
    IOptions<ScannerOptions> options, Store store, LatencyAnalyzer analyzer, RiskScorer scorer, PresenceMonitor presence, NetworkState network, ILogger<ScannerWorker> log)
    : BackgroundService
{
    private readonly ScannerOptions _o = options.Value;
    private string? _lastNetwork;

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
        var (subnet, networkId, linkType) = ResolveNetwork();
        network.Id = networkId;
        network.LinkType = linkType;
        if (networkId != _lastNetwork)
        {
            log.LogInformation("Scanning {Subnet} (network {Network})", subnet, networkId);
            _lastNetwork = networkId;
        }
        var ips = SubnetEnumerator.Hosts(subnet).Where(ip => !self.Contains(ip.ToString())).ToList();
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
            subnet, ips.Count, results.ToList(), arp, _o.MissesBeforeOffline, networkId, _o.ReassociationMinutes, linkType);

        // Look for abnormal latency now that this scan's readings are saved.
        int alerts = analyzer.Analyze(started.ToUnixTimeSeconds());
        if (alerts > 0) log.LogWarning("{Count} latency anomaly alert(s) raised", alerts);

        // Score each device's overall fault risk (loss, flapping, latency trend, downtime).
        int riskAlerts = scorer.Run(started.ToUnixTimeSeconds());
        if (riskAlerts > 0) log.LogWarning("{Count} fault-risk alert(s) raised", riskAlerts);

        // Compare who is online now with each device's usual routine.
        int presenceAlerts = presence.Run(started.ToUnixTimeSeconds(), networkId);
        if (presenceAlerts > 0) log.LogWarning("{Count} presence alert(s) raised", presenceAlerts);

        int upCount = results.Count(r => r.IsUpGiven(arp));
        if (ips.Count >= 50 && upCount > ips.Count * 0.6)
            log.LogWarning("{Up} of {Total} addresses answered, which is unusual for a small network. " +
                           "Check that this machine is on the network being scanned (Scanner:Subnet).", upCount, ips.Count);

        log.LogInformation("Scan done in {Sec:F1}s: {Up}/{Total} hosts up",
            (finished - started).TotalSeconds, upCount, ips.Count);
    }

    /// <summary>"auto" scans the network of the active adapter that has a default gateway, re-detected every scan so
    /// moving between networks (for example a phone hotspot that hands out a different subnet each time) just works.
    /// Anything else is used as a CIDR block as written.</summary>
    /// <summary>The subnet to scan and an id for the network it belongs to (subnet plus gateway address), so devices met on
    /// one network are never confused with, or marked offline on, another.</summary>
    private (string Subnet, string NetworkId, string LinkType) ResolveNetwork()
    {
        if (!string.Equals(_o.Subnet, "auto", StringComparison.OrdinalIgnoreCase)) return (_o.Subnet, $"{_o.Subnet}|", "unknown");

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            var props = nic.GetIPProperties();
            var gateway = props.GatewayAddresses.FirstOrDefault(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            if (gateway is null) continue;   // skips WSL, Tailscale, Docker and other virtual adapters

            var addr = props.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            if (addr is null || addr.PrefixLength > 30) continue;

            // A very large network is narrowed to the /22 around this machine to keep a scan bounded.
            var cidr = SubnetEnumerator.ToCidr(addr.Address, Math.Max(addr.PrefixLength, 22));
            string link = nic.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => "wifi",
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx => "wired",
                _ => "other"
            };
            return (cidr, $"{cidr}|{gateway.Address}", link);
        }
        throw new InvalidOperationException(
            "No active network with a default gateway was found. Connect to a network or set Scanner:Subnet.");
    }

    private static HashSet<string> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.Address.ToString())
            .ToHashSet();
}

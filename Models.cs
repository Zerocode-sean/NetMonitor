namespace NetMonitor;

public sealed class ScannerOptions
{
    public string Subnet { get; set; } = "192.168.1.0/24";
    public int IntervalSeconds { get; set; } = 60;
    public int PingsPerHost { get; set; } = 3;
    public int PingTimeoutMs { get; set; } = 1000;
    public int PortTimeoutMs { get; set; } = 500;
    public int[] Ports { get; set; } = [80, 443, 53];
    public int MaxParallelism { get; set; } = 64;
    /// <summary>Consecutive missed scans before a device is declared offline (debounce).</summary>
    public int MissesBeforeOffline { get; set; } = 2;
    public int RawRetentionDays { get; set; } = 14;
    public string DbPath { get; set; } = "netmonitor.db";
}

/// <param name="Alive">Host answered the TCP probe (open OR actively refused). A refusal proves the host is up.</param>
public sealed record PortResult(int Port, bool Open, bool Alive, double Ms);

public sealed record HostResult(
    string Ip, int PingsSent, int PingsOk, double? AvgLatencyMs, IReadOnlyList<PortResult> Ports)
{
    /// <summary>Up if it answers ping OR responds on any TCP port (catches hosts that block ICMP).</summary>
    public bool IsUp => PingsOk > 0 || Ports.Any(p => p.Alive);

    /// <summary>ICMP loss %. Null when the host is up but never answers ICMP, so the prediction
    /// engine does not mistake "blocks ping" for "100% packet loss".</summary>
    public double? LossPct => PingsOk == 0 && IsUp ? null : PingsSent == 0 ? null : 100.0 * (PingsSent - PingsOk) / PingsSent;

    public bool PortOpen(int port) => Ports.Any(p => p.Port == port && p.Open);
}

public sealed record DeviceRow(long Id, string Key, string Status, int MissCount, long LastSeen, long StatusSince);

public sealed record DeviceDto(
    long Id, string? Mac, string Ip, string? Label, string Status,
    long StatusSince, long LastSeen, bool IsRandomizedMac);

public sealed record SummaryDto(
    int TotalDevices, int Online, int Offline,
    long? LastScanAt, long? LastScanDurationSec, int LastScanHostsUp,
    long TotalScans, long TotalReadings);

public sealed record ReadingDto(
    long Ts, string Status, double? LatencyMs, double? LossPct,
    bool? HttpOpen, bool? HttpsOpen, bool? DnsOpen);

public sealed record EventDto(
    long Id, long DeviceId, string DeviceName, string Ip,
    long Ts, string Type, long? DurationS, string? Details);

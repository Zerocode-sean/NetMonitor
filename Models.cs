namespace NetMonitor;

public sealed class ScannerOptions
{
  public string Subnet { get; set; } = "10.113.186.86/24";
  public int IntervalSeconds { get; set; } = 60;
  public int PingsPerHost { get; set; } = 3;
  public int PingTimeoutMs { get; set; } = 1000;
  public int PortTimeoutMs { get; set; } = 500;
  public int[] Ports { get; set; } = [ 22, 80, 443 ];
    public int MaxParallelism { get; set; } = 64;
  /// <summary>Consecutive missed scans before a device is declared offline (debounce).</summary>
  public int MissesBeforeOffline { get; set; } = 2;
  public int RawRetentionDays { get; set; } = 14;
  public string DbPath { get; set; } = "netmonitor.db";
}

/// <param name="Alive">Host answered the TCP probe (open OR actively refused). A refusal proves the host is up.</param>
/// <param name="Ms">The time taken for the operation in milliseconds.</param>
/// <param name="open">Indicates if the port is open.</param>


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

public sealed record DeviceDto(
    long Id, string ? Mac , string  IP,  string ? label, string status, 
    long StatusSince, long LastSeen, bool isRandomizedMac
);

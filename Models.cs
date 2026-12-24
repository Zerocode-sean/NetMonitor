namespace NetMonitor;

public sealed class ScannerOptions
{
    public string Subnet { get; set; } = "auto";
    public int IntervalSeconds { get; set; } = 60;
    public int PingsPerHost { get; set; } = 3;
    public int PingTimeoutMs { get; set; } = 1000;
    public int PortTimeoutMs { get; set; } = 500;
    public int[] Ports { get; set; } = [80, 443, 53];
    public int MaxParallelism { get; set; } = 64;
    /// <summary>Consecutive missed scans before a device is declared offline (debounce).</summary>
    public int MissesBeforeOffline { get; set; } = 2;
    /// <summary>An address that answers again within this many minutes of a known device is treated as that same device
    /// even if its MAC is missing or has changed (phones re-randomise their MAC). A longer gap means a different device
    /// may have been given the address, so it is recorded separately.</summary>
    public int ReassociationMinutes { get; set; } = 10;
    public int RawRetentionDays { get; set; } = 14;
    public string DbPath { get; set; } = "netmonitor.db";
}

/// <param name="Alive">Host answered the TCP probe (open OR actively refused). A refusal proves the host is up.</param>
public sealed record PortResult(int Port, bool Open, bool Alive, double Ms);

public sealed record HostResult(
    string Ip, int PingsSent, int PingsOk, double? AvgLatencyMs, IReadOnlyList<PortResult> Ports)
{
    /// <summary>Up if it answers ping or accepts a TCP connection. A refused connection (RST) only counts when the
    /// ARP table also has an entry for the address, i.e. the host is on our own network segment. Without that
    /// check, a firewall, VPN or carrier network that refuses connections to unreachable addresses would make
    /// every address look alive.</summary>
    public bool IsUpGiven(IReadOnlyDictionary<string, string> arp) =>
        PingsOk > 0 || Ports.Any(p => p.Open) || (Ports.Any(p => p.Alive) && arp.ContainsKey(Ip));

    /// <summary>ICMP loss %. Null when no ping was answered (an up host that blocks ICMP), so the prediction
    /// engine does not mistake "blocks ping" for "100% packet loss". Only used for hosts judged up.</summary>
    public double? LossPct => PingsOk == 0 || PingsSent == 0 ? null : 100.0 * (PingsSent - PingsOk) / PingsSent;

    public bool PortOpen(int port) => Ports.Any(p => p.Port == port && p.Open);
}

public sealed record DeviceRow(long Id, string Key, string Status, int MissCount, long LastSeen, long StatusSince, string Ip, string? NetworkId);

public sealed record DeviceDto(
    long Id, string? Mac, string Ip, string? Label, string Status,
    long StatusSince, long LastSeen, bool IsRandomizedMac, string? NetworkId = null, bool OnCurrentNetwork = true);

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

/// <summary>Tuning for the latency anomaly detector. Every value has a default; the "Analysis" section
/// of appsettings.json is optional.</summary>
public sealed class AnalysisOptions
{
    /// <summary>EWMA smoothing factor: higher adapts faster to new latency levels.</summary>
    public double Alpha { get; set; } = 0.1;
    /// <summary>How the "normal" level is estimated. "median" (default) uses the median and median absolute deviation
    /// of recent readings, so a burst of extreme values cannot blind the detector afterwards. "ewma" is the
    /// exponentially weighted mean and variance, which adapts smoothly but is skewed by outliers.</summary>
    public string Baseline { get; set; } = "median";
    /// <summary>Number of readings (before the newest few) used for the median baseline.</summary>
    public int BaselineWindow { get; set; } = 200;
    /// <summary>A reading counts as abnormal when it is at least this many standard deviations above baseline.</summary>
    public double ZThreshold { get; set; } = 3.0;
    /// <summary>How many consecutive abnormal readings are needed before alerting (filters one-off spikes).</summary>
    public int ConsecutiveSamples { get; set; } = 3;
    /// <summary>Minimum baseline readings before a device is analysed at all.</summary>
    public int MinBaselineSamples { get; set; } = 30;
    public int HistoryHours { get; set; } = 24;
    /// <summary>Smallest standard deviation used, in ms, so tiny wired-LAN jitter cannot cause alerts.</summary>
    public double MinStdMs { get; set; } = 1.0;
    /// <summary>Standard deviation is also never below this fraction of the baseline mean.</summary>
    public double RelativeStdFloor { get; set; } = 0.15;
    /// <summary>After an alert, the same device is not alerted again for this long.</summary>
    public int CooldownMinutes { get; set; } = 10;
    /// <summary>Enables POST /api/devices/{id}/inject-latency, a test that writes synthetic readings into the
    /// history. Off by default; leave it off on any network you do not control, because the API has no login.</summary>
    public bool AllowFaultInjection { get; set; } = false;
}

public sealed record PredictionDto(
    long Id, long? DeviceId, string? DeviceName, long Ts, string Kind,
    double? RiskScore, string? RiskLevel, string? DetailsJson, bool Acknowledged);

/// <summary>Tuning for the fault-risk score. Every value has a default; the "Risk" section of appsettings.json is optional.
/// Each warning sign is scaled to 0..1 against its "Full" level, multiplied by its weight, and the points are added
/// and capped at 100.</summary>
public sealed class RiskOptions
{
    public int RecentMinutes { get; set; } = 30;          // window for packet loss and latency trend
    public int FlapWindowHours { get; set; } = 6;
    public int DowntimeWindowHours { get; set; } = 24;
    public double LossFullPct { get; set; } = 20;         // average packet loss that counts as fully serious
    public int FlapFullCount { get; set; } = 4;           // outages in the flap window that count as fully serious
    public double TrendFullZ { get; set; } = 4;           // latency rise, in units of normal variation, that counts as fully serious
    public double DowntimeFullMinutes { get; set; } = 30; // minutes offline per day that count as fully serious
    public double LossWeight { get; set; } = 50;
    public double FlapWeight { get; set; } = 35;
    public double TrendWeight { get; set; } = 35;
    public double DowntimeWeight { get; set; } = 20;
    public double MediumAt { get; set; } = 30;
    public double HighAt { get; set; } = 60;
    public int MinRecentReadings { get; set; } = 10;
    public int TrendSamples { get; set; } = 40;           // most recent readings used for the trend line
    public int TrendBaselineReadings { get; set; } = 200; // older readings used to judge what is normal
    public int CooldownMinutes { get; set; } = 30;        // minimum time between risk alerts for one device
}

/// <summary>Tuning for the presence forecast. Every value has a default; the "Presence" section of appsettings.json is optional.</summary>
public sealed class PresenceOptions
{
    /// <summary>Readings an hour needs before it counts as an observation (an hour the app barely saw says little).</summary>
    public int MinSamplesPerHour { get; set; } = 5;
    /// <summary>Observations of the same weekday and hour needed to forecast from that exact slot.</summary>
    public int MinWeeklyObservations { get; set; } = 6;
    /// <summary>Observations needed to forecast from weekday/weekend pooling, or from the hour of day alone.</summary>
    public int MinDaytypeObservations { get; set; } = 4;
    /// <summary>"Usually online": at least this share of comparable hours...</summary>
    public double ExpectedOnlineAt { get; set; } = 0.85;
    /// <summary>...and the 95% lower confidence bound of that share is at least this, so a few lucky hours do not count.</summary>
    public double ConfidenceLower { get; set; } = 0.6;
    /// <summary>"Usually offline": at most this share of comparable hours...</summary>
    public double ExpectedOfflineAt { get; set; } = 0.1;
    /// <summary>...and the 95% upper confidence bound is at most this.</summary>
    public double ConfidenceUpper { get; set; } = 0.3;
    /// <summary>Offline this long while usually online raises an absence alert.</summary>
    public int AbsenceMinutes { get; set; } = 30;
    /// <summary>Online this long while usually offline raises an unusual-presence alert.</summary>
    public int UnusualPresenceMinutes { get; set; } = 15;
    public int CooldownMinutes { get; set; } = 120;
    public int ProfileRefreshMinutes { get; set; } = 60;
}

/// <summary>Who is running the research programme and how to reach them. Sharing stays off until a contact address is set.</summary>
public sealed class ResearchOptions
{
    public string ProjectName { get; set; } = "NetMonitor research";
    /// <summary>Required for sharing to be available: people must be able to ask questions and withdraw their data.</summary>
    public string ContactEmail { get; set; } = "";
    /// <summary>Where to send the exported file, in plain words (for example a link or an address).</summary>
    public string SendInstructions { get; set; } = "";
    public string RetentionNote { get; set; } = "Shared data is kept for the duration of the research project, then deleted or fully anonymised.";
}

public sealed record ConsentRequest(bool Granted);

// Rows the research export reads. Internal ids and keys are replaced by pseudonyms before anything is written out.
public sealed record ExportDevice(long Id, string Key, string? NetworkId, bool RandomizedMac, long FirstSeen);
public sealed record ExportNetwork(string NetworkId, long FirstSeen, long LastSeen, string? LinkType);
public sealed record RawReading(long DeviceId, long Ts, string Status, double? LatencyMs, double? LossPct);
public sealed record HourlyRow(long DeviceId, long HourStart, int Samples, int UpSamples, double? AvgLatencyMs, double? MaxLatencyMs, double? AvgLossPct);
public sealed record ExportEvent(long DeviceId, long Ts, string Type, long? DurationS);
public sealed record ExportAlert(long? DeviceId, long Ts, string Kind, double? Score, string? Level, string? Verdict);

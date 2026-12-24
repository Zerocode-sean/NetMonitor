using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NetMonitor.Data;

namespace NetMonitor.Research;

/// <summary>
/// Writes the research export: a JSON document of pseudonymised network-quality data, in schema version 1.x.
///
/// What goes in: 5-minute summaries per device (readings, how many were up, latency median/95th percentile/max, packet loss),
/// hourly summaries for older history, outage events, alerts with the user's verdict, the app's settings, and a few facts about
/// the setup (operating system type, time zone offset, wired or Wi-Fi).
/// What never goes in: IP addresses, MAC addresses, device names or labels, network names, subnets, open ports, alert texts.
///
/// Compatibility rule for later versions: within 1.x fields are only ever added, never renamed or removed. Readers ignore fields
/// they do not know. A breaking change becomes 2.0.
/// </summary>
public sealed class ResearchExport(
    Store store, InstallIdentity identity, IOptions<ScannerOptions> scanner, IOptions<AnalysisOptions> analysis, IOptions<RiskOptions> risk)
{
    public const string SchemaVersion = "1.0";
    private const int BucketSeconds = 300;

    /// <summary>How much an export would contain, without writing it.</summary>
    public sealed record Summary(long From, long To, int Devices, int Networks, long SeriesRows, long HourlyRows, long Events, long Alerts, long ApproxCompressedBytes);

    public Summary Summarise(int days, long? now = null)
    {
        var (from, to) = Range(days, now);
        var c = store.CountExportRows(from, to);
        long rows = c.Series + c.Hourly + c.Events + c.Alerts;
        return new Summary(from, to, store.GetExportDevices().Count, store.GetExportNetworks().Count, c.Series, c.Hourly, c.Events, c.Alerts,
            rows * 70 / 6);   // about 70 bytes of JSON per row, compressing roughly six to one
    }

    /// <summary>Writes the export as JSON. With <paramref name="maxRows"/> set, each list is cut short and the output is indented
    /// (used for the on-screen preview).</summary>
    public void Write(Stream output, int days, int? maxRows = null, long? now = null)
    {
        long nowTs = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (from, to) = Range(days, nowTs);
        var devices = store.GetExportDevices();
        var deviceCode = devices.ToDictionary(d => d.Id, d => identity.Code("d", d.Key));
        var networks = store.GetExportNetworks();

        using var w = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = maxRows is not null });
        w.WriteStartObject();
        w.WriteString("schema", "netmonitor.export");
        w.WriteString("schemaVersion", SchemaVersion);
        w.WriteNumber("exportedAt", nowTs);
        w.WriteNumber("rangeFrom", from);
        w.WriteNumber("rangeTo", to);
        w.WriteNumber("bucketSeconds", BucketSeconds);

        w.WriteStartObject("app");
        w.WriteString("version", Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown");
        w.WriteString("os", OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "other");
        w.WriteString("arch", RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant());
        w.WriteString("runtime", Environment.Version.ToString(3));
        w.WriteEndObject();

        w.WriteStartObject("install");
        w.WriteString("id", identity.Id);
        w.WriteNumber("timezoneOffsetMinutes", (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow).TotalMinutes);
        w.WriteEndObject();

        var s = scanner.Value; var a = analysis.Value; var r = risk.Value;
        w.WriteStartObject("settings");
        w.WriteNumber("scanIntervalSeconds", s.IntervalSeconds);
        w.WriteNumber("pingsPerHost", s.PingsPerHost);
        w.WriteNumber("missesBeforeOffline", s.MissesBeforeOffline);
        w.WriteStartObject("latencyDetector");
        w.WriteString("baseline", a.Baseline);
        w.WriteNumber("zThreshold", a.ZThreshold);
        w.WriteNumber("consecutiveSamples", a.ConsecutiveSamples);
        w.WriteNumber("minStdMs", a.MinStdMs);
        w.WriteEndObject();
        w.WriteStartObject("riskScore");
        w.WriteNumber("mediumAt", r.MediumAt);
        w.WriteNumber("highAt", r.HighAt);
        w.WriteNumber("recentMinutes", r.RecentMinutes);
        w.WriteEndObject();
        w.WriteEndObject();

        // Networks and devices appear only as codes. Nothing here can be turned back into an address or a name.
        var networkCode = new Dictionary<string, string>();
        w.WriteStartArray("networks");
        foreach (var n in networks)
        {
            string code = identity.Code("n", n.NetworkId);
            networkCode[n.NetworkId] = code;
            w.WriteStartObject();
            w.WriteString("id", code);
            w.WriteString("kind", n.LinkType ?? "unknown");
            int? prefix = PrefixOf(n.NetworkId);
            if (prefix is int p) w.WriteNumber("subnetPrefix", p);
            w.WriteNumber("firstSeen", n.FirstSeen);
            w.WriteNumber("lastSeen", n.LastSeen);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("devices");
        foreach (var d in devices)
        {
            w.WriteStartObject();
            w.WriteString("id", deviceCode[d.Id]);
            if (d.NetworkId is not null && networkCode.TryGetValue(d.NetworkId, out var nc)) w.WriteString("network", nc);
            w.WriteBoolean("randomizedMac", d.RandomizedMac);
            w.WriteNumber("firstSeen", d.FirstSeen);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        long seriesRows = 0, hourlyRows = 0, eventRows = 0, alertRows = 0;

        // 5-minute summaries, built from the raw readings still stored on this computer.
        w.WriteStartArray("series");
        {
            var latency = new List<double>(); var loss = new List<double>();
            long currentDevice = -1, currentBucket = -1; int n = 0, up = 0;

            void Flush()
            {
                if (n == 0 || !deviceCode.TryGetValue(currentDevice, out var code)) { Reset(); return; }
                w.WriteStartObject();
                w.WriteString("d", code);
                w.WriteNumber("t", currentBucket);
                w.WriteNumber("n", n);
                w.WriteNumber("up", up);
                if (latency.Count > 0)
                {
                    latency.Sort();
                    w.WriteNumber("latMed", Math.Round(Percentile(latency, 0.5), 2));
                    w.WriteNumber("latP95", Math.Round(Percentile(latency, 0.95), 2));
                    w.WriteNumber("latMax", Math.Round(latency[^1], 2));
                }
                if (loss.Count > 0) w.WriteNumber("loss", Math.Round(loss.Average(), 1));
                w.WriteEndObject();
                seriesRows++;
                Reset();
            }
            void Reset() { latency.Clear(); loss.Clear(); n = 0; up = 0; }

            foreach (var reading in store.StreamReadings(from, to))
            {
                long bucket = reading.Ts / BucketSeconds * BucketSeconds;
                if (reading.DeviceId != currentDevice || bucket != currentBucket)
                {
                    Flush();
                    if (maxRows is int cap && seriesRows >= cap) { currentDevice = -1; break; }
                    currentDevice = reading.DeviceId; currentBucket = bucket;
                }
                n++;
                if (reading.Status == "up") up++;
                if (reading.LatencyMs is double l) latency.Add(l);
                if (reading.Status == "down") loss.Add(100); else if (reading.LossPct is double p) loss.Add(p);
            }
            Flush();
        }
        w.WriteEndArray();

        // Hourly summaries for history older than the raw readings.
        w.WriteStartArray("hourly");
        foreach (var h in store.StreamHourlyRows(from, to))
        {
            if (maxRows is int cap && hourlyRows >= cap) break;
            if (!deviceCode.TryGetValue(h.DeviceId, out var code)) continue;
            w.WriteStartObject();
            w.WriteString("d", code);
            w.WriteNumber("t", h.HourStart);
            w.WriteNumber("n", h.Samples);
            w.WriteNumber("up", h.UpSamples);
            if (h.AvgLatencyMs is double avg) w.WriteNumber("latAvg", Math.Round(avg, 2));
            if (h.MaxLatencyMs is double max) w.WriteNumber("latMax", Math.Round(max, 2));
            if (h.AvgLossPct is double ls) w.WriteNumber("loss", Math.Round(ls, 1));
            w.WriteEndObject();
            hourlyRows++;
        }
        w.WriteEndArray();

        w.WriteStartArray("events");
        foreach (var e in store.GetExportEvents(from))
        {
            if (maxRows is int cap && eventRows >= cap) break;
            if (!deviceCode.TryGetValue(e.DeviceId, out var code)) continue;
            w.WriteStartObject();
            w.WriteString("d", code);
            w.WriteNumber("t", e.Ts);
            w.WriteString("type", e.Type);
            if (e.DurationS is long dur) w.WriteNumber("durationS", dur);
            w.WriteEndObject();
            eventRows++;
        }
        w.WriteEndArray();

        // Alerts carry only their kind, level, score and the user's verdict. The alert text is left out on purpose.
        w.WriteStartArray("alerts");
        foreach (var al in store.GetExportAlerts(from))
        {
            if (maxRows is int cap && alertRows >= cap) break;
            w.WriteStartObject();
            if (al.DeviceId is long id && deviceCode.TryGetValue(id, out var code)) w.WriteString("d", code);
            w.WriteNumber("t", al.Ts);
            w.WriteString("kind", al.Kind);
            if (al.Score is double sc) w.WriteNumber("score", Math.Round(sc, 1));
            if (al.Level is not null) w.WriteString("level", al.Level);
            if (al.Verdict is not null) w.WriteString("verdict", al.Verdict);
            w.WriteEndObject();
            alertRows++;
        }
        w.WriteEndArray();

        w.WriteStartObject("counts");
        w.WriteNumber("devices", devices.Count);
        w.WriteNumber("networks", networks.Count);
        w.WriteNumber("series", seriesRows);
        w.WriteNumber("hourly", hourlyRows);
        w.WriteNumber("events", eventRows);
        w.WriteNumber("alerts", alertRows);
        w.WriteBoolean("truncated", maxRows is not null);
        w.WriteEndObject();

        w.WriteEndObject();
        w.Flush();
    }

    private static (long From, long To) Range(int days, long? now)
    {
        long nowTs = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long to = nowTs / BucketSeconds * BucketSeconds;   // only complete 5-minute buckets
        return (to - Math.Clamp(days, 1, 90) * 86400L, to);
    }

    private static int? PrefixOf(string networkId)
    {
        var subnet = networkId.Split('|')[0];
        var slash = subnet.IndexOf('/');
        return slash > 0 && int.TryParse(subnet[(slash + 1)..], out var p) ? p : null;
    }

    private static double Percentile(List<double> sorted, double q) => sorted[Math.Min(sorted.Count - 1, (int)Math.Floor(q * (sorted.Count - 1)))];
}

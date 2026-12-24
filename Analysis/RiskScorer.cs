using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NetMonitor.Data;

namespace NetMonitor.Analysis;

/// <summary>One warning sign in a risk score: what was measured, how serious it is (0 to 1), and the points it adds.</summary>
public sealed record RiskComponent(string Name, string Detail, double Fraction, double Points);

public sealed record RiskAssessment(double Score, string Level, IReadOnlyList<RiskComponent> Components, string Summary);

public sealed record DeviceRisk(long DeviceId, string Name, RiskAssessment Risk);

/// <summary>
/// Fault-risk score (0 to 100) for each online device, built from four independent warning signs:
///   packet loss over the last few minutes, flapping (repeated outages), a rising latency trend, and recent downtime.
/// Each sign is scaled to 0..1 against a "this is as bad as it gets" level, multiplied by its weight, and the points are
/// added and capped at 100. One serious sign is enough for Medium; two serious signs reach High. Because the score is a
/// sum of named parts, every alert can say exactly which signs raised it.
/// </summary>
public sealed class RiskScorer(Store store, IOptions<RiskOptions> riskOptions, IOptions<AnalysisOptions> analysisOptions)
{
    private const string Kind = "FAULT_RISK";
    private readonly RiskOptions _r = riskOptions.Value;
    private readonly AnalysisOptions _a = analysisOptions.Value;
    private readonly ConcurrentDictionary<long, RiskAssessment> _latest = new();   // newest assessment per device, from the last scan

    /// <summary>Scores every device seen in the scan at <paramref name="scanTs"/> and records an alert for those at
    /// Medium or above. Returns the number of alerts raised.</summary>
    public int Run(long scanTs)
    {
        int raised = 0;
        foreach (var d in store.GetDevices().Where(d => d.Status == "online" && d.LastSeen == scanTs))
        {
            var risk = Assess(d.Id, scanTs);
            _latest[d.Id] = risk;
            if (risk.Score < _r.MediumAt) continue;
            if (store.HasRecentPrediction(d.Id, Kind, scanTs - _r.CooldownMinutes * 60L)) continue;

            var details = JsonSerializer.Serialize(new
            {
                summary = risk.Summary,
                mediumAt = _r.MediumAt,
                highAt = _r.HighAt,
                components = risk.Components.Select(c => new { name = c.Name, detail = c.Detail, points = Math.Round(c.Points, 1) })
            });
            store.InsertPrediction(d.Id, scanTs, Kind, risk.Score, risk.Level, details);
            raised++;
        }
        return raised;
    }

    /// <summary>Current risk for every online device, highest first (served at /api/risk). Uses the assessments made at
    /// the last scan, so the dashboard can poll this often without touching the database for every device; a device that
    /// has no assessment yet (just after start-up) is assessed on the spot.</summary>
    public IReadOnlyList<DeviceRisk> AssessAll(string? networkId = null)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return store.GetDevices()
            .Where(d => d.Status == "online" && (networkId is null || d.NetworkId == networkId))
            .Select(d => new DeviceRisk(d.Id, d.Label ?? d.Ip, _latest.TryGetValue(d.Id, out var cached) ? cached : Assess(d.Id, now)))
            .OrderByDescending(x => x.Risk.Score)
            .ToList();
    }

    public RiskAssessment Assess(long deviceId, long nowTs)
    {
        var readings = store.GetHistory(deviceId, 6);     // oldest first; enough for the recent window plus a baseline
        var events = store.GetEvents(500, deviceId);      // newest first
        return Score(readings, events, nowTs, _r, _a);
    }

    /// <summary>Pure function (no database), so the evaluation harness can test it on simulated devices.
    /// <paramref name="readings"/> must be oldest first.</summary>
    public static RiskAssessment Score(
        IReadOnlyList<ReadingDto> readings, IReadOnlyList<EventDto> events, long nowTs, RiskOptions r, AnalysisOptions a)
    {
        long recentFrom = nowTs - r.RecentMinutes * 60L;
        var recent = readings.Where(x => x.Ts >= recentFrom).ToList();

        // 1. Packet loss: average ICMP loss over the recent window. A missed scan counts as 100% loss. Readings with
        //    unknown loss (a host that never answers ping) are skipped, not treated as loss.
        var losses = new List<double>();
        foreach (var x in recent)
        {
            if (x.Status == "down") losses.Add(100);
            else if (x.LossPct is double lp) losses.Add(lp);
        }
        double lossFraction = 0;
        string lossDetail;
        if (losses.Count < r.MinRecentReadings)
        {
            lossDetail = $"not enough recent readings ({losses.Count} of {r.MinRecentReadings})";
        }
        else
        {
            double avg = losses.Average();
            lossFraction = Clamp01(avg / r.LossFullPct);
            lossDetail = $"{avg:0.#}% average packet loss over the last {r.RecentMinutes} min";
        }

        // 2. Flapping: how many times the device dropped offline recently.
        long flapFrom = nowTs - r.FlapWindowHours * 3600L;
        int outages = events.Count(e => e.Type == "WENT_OFFLINE" && e.Ts >= flapFrom);
        double flapFraction = Clamp01((double)outages / r.FlapFullCount);
        string flapDetail = $"{outages} outage(s) in the last {r.FlapWindowHours} h";

        // 3. Latency trend: robust slope (Theil-Sen) of recent latency, measured against the device's normal variation.
        //    No verdict until at least 20 older readings exist to say what "normal" is.
        var recentLatency = recent
            .Where(x => x.Status == "up" && x.LatencyMs is not null)
            .Select(x => x.LatencyMs!.Value)
            .ToList();
        if (recentLatency.Count > r.TrendSamples)
            recentLatency = recentLatency.GetRange(recentLatency.Count - r.TrendSamples, r.TrendSamples);

        var baseline = readings
            .Where(x => x.Ts < recentFrom && x.Status == "up" && x.LatencyMs is not null)
            .Select(x => x.LatencyMs!.Value)
            .ToList();
        if (baseline.Count > r.TrendBaselineReadings)
            baseline = baseline.GetRange(baseline.Count - r.TrendBaselineReadings, r.TrendBaselineReadings);

        double trendFraction = 0;
        string trendDetail;
        if (recentLatency.Count < r.MinRecentReadings || baseline.Count < 20)
        {
            trendDetail = "still building a baseline";
        }
        else
        {
            double center = Median(baseline);
            double mad = Median(baseline.Select(v => Math.Abs(v - center)).ToList()) * 1.4826;
            double spread = Math.Max(mad, Math.Max(a.MinStdMs, a.RelativeStdFloor * center));
            double rise = TheilSenSlope(recentLatency) * (recentLatency.Count - 1);
            double z = rise / spread;
            trendFraction = Clamp01(z / r.TrendFullZ);
            trendDetail = rise > 0
                ? $"latency rising about {rise:0.#} ms over the last {recentLatency.Count} readings ({z:0.#}x its normal variation)"
                : "latency steady or falling";
        }

        // 4. Recent downtime: total time spent offline over the last day, from completed outages.
        long downFrom = nowTs - r.DowntimeWindowHours * 3600L;
        long downSeconds = events
            .Where(e => e.Type == "CAME_ONLINE" && e.Ts >= downFrom && e.DurationS is not null)
            .Sum(e => e.DurationS!.Value);
        double downFraction = Clamp01(downSeconds / (r.DowntimeFullMinutes * 60.0));
        string downDetail = $"{downSeconds / 60.0:0.#} min offline in the last {r.DowntimeWindowHours} h";

        var components = new List<RiskComponent>
        {
            new("Packet loss", lossDetail, lossFraction, lossFraction * r.LossWeight),
            new("Flapping", flapDetail, flapFraction, flapFraction * r.FlapWeight),
            new("Latency trend", trendDetail, trendFraction, trendFraction * r.TrendWeight),
            new("Recent downtime", downDetail, downFraction, downFraction * r.DowntimeWeight)
        };

        double score = Math.Round(Math.Min(100, components.Sum(c => c.Points)), 1);
        string level = score >= r.HighAt ? "High" : score >= r.MediumAt ? "Medium" : "Low";

        var drivers = components.Where(c => c.Points >= 1).OrderByDescending(c => c.Points).Take(2).Select(c => c.Detail).ToList();
        string summary = drivers.Count == 0 ? "No signs of degradation." : string.Join("; ", drivers);

        return new RiskAssessment(score, level, components, summary);
    }

    private static double Clamp01(double v) => Math.Max(0, Math.Min(1, v));

    private static double Median(List<double> values)
    {
        var s = values.OrderBy(v => v).ToList();
        int n = s.Count;
        return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2.0;
    }

    /// <summary>Median of the slopes between every pair of points: a trend line that a few wild readings cannot tilt.</summary>
    private static double TheilSenSlope(List<double> ys)
    {
        var slopes = new List<double>(ys.Count * (ys.Count - 1) / 2);
        for (int i = 0; i < ys.Count; i++)
            for (int j = i + 1; j < ys.Count; j++)
                slopes.Add((ys[j] - ys[i]) / (j - i));
        return Median(slopes);
    }
}

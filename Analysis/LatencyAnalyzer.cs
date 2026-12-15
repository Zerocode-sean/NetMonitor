using System.Text.Json;
using Microsoft.Extensions.Options;
using NetMonitor.Data;

namespace NetMonitor.Analysis;

/// <summary>Result of a positive detection; everything here is written to the alert so it can be explained.</summary>
public sealed record AnomalyResult(
    double BaselineMeanMs, double BaselineStdMs, double[] RecentMs, double[] ZScores,
    double AvgZ, string Level, double Score);

/// <summary>The detector's working for one device, whether or not it raised an alert.
/// Served at /api/devices/{id}/analysis to answer "why is there no alert?".
/// BaselineMeanMs is the baseline centre: the EWMA mean, or the median when Baseline is "median".
/// BaselineStdMs is the matching spread (EWMA deviation, or median absolute deviation scaled to match).</summary>
public sealed record Diagnosis(
    int Samples, int SamplesNeeded, double? BaselineMeanMs, double? BaselineStdMs,
    double[] RecentMs, double[] ZScores, double ZThreshold, bool Triggered, string Reason);

/// <summary>
/// Latency anomaly detection against a baseline of the device's own recent history.
///
/// For each online device: estimate a baseline centre and spread from its history EXCLUDING the newest few
/// readings (median and MAD by default, or EWMA), then score those newest readings as z = (latency - centre) / spread. An alert is raised only when
/// ALL of the newest readings are at least ZThreshold standard deviations above baseline, so a single
/// spike does not trigger it.
/// </summary>
public sealed class LatencyAnalyzer(Store store, IOptions<AnalysisOptions> options)
{
    private const string Kind = "LATENCY_ANOMALY";
    private readonly AnalysisOptions _o = options.Value;

    /// <summary>Analyses every device that was seen in the scan at <paramref name="scanTs"/>.
    /// Returns the number of alerts raised.</summary>
    public int Analyze(long scanTs)
    {
        int raised = 0;
        foreach (var d in store.GetDevices().Where(d => d.Status == "online" && d.LastSeen == scanTs))
        {
            var latencies = GetLatencies(d.Id);
            var result = Evaluate(latencies, _o);
            if (result is null) continue;

            // Cooldown: one alert per device per window, not one per scan while the problem lasts.
            if (store.HasRecentPrediction(d.Id, Kind, scanTs - _o.CooldownMinutes * 60L)) continue;

            var details = JsonSerializer.Serialize(new
            {
                metric = "latency_ms",
                baselineMeanMs = Math.Round(result.BaselineMeanMs, 2),
                baselineStdMs = Math.Round(result.BaselineStdMs, 2),
                recentMs = result.RecentMs.Select(x => Math.Round(x, 2)),
                zScores = result.ZScores.Select(z => Math.Round(z, 1)),
                zThreshold = _o.ZThreshold,
                consecutive = _o.ConsecutiveSamples,
                baselineSamples = latencies.Count - _o.ConsecutiveSamples,
                baselineMethod = _o.Baseline,
                alpha = _o.Alpha
            });

            store.InsertPrediction(d.Id, scanTs, Kind, result.Score, result.Level, details);
            raised++;
        }
        return raised;
    }

    /// <summary>What the detector currently sees for one device (used by the analysis endpoint).</summary>
    public Diagnosis DiagnoseDevice(long deviceId) => Diagnose(GetLatencies(deviceId), _o);

    private List<double> GetLatencies(long deviceId) =>
        store.GetHistory(deviceId, _o.HistoryHours)
            .Where(r => r.Status == "up" && r.LatencyMs is not null)
            .Select(r => r.LatencyMs!.Value)
            .ToList();

    /// <summary>Pure function (no database): the single place the detection maths lives. The live detector,
    /// the analysis endpoint and the evaluation harness all use it. <paramref name="latenciesMs"/> is oldest first.</summary>
    public static Diagnosis Diagnose(IReadOnlyList<double> latenciesMs, AnalysisOptions o)
    {
        int k = o.ConsecutiveSamples;
        int needed = o.MinBaselineSamples + k;
        if (latenciesMs.Count < needed)
        {
            var tail = latenciesMs.Skip(Math.Max(0, latenciesMs.Count - k)).ToArray();
            return new Diagnosis(latenciesMs.Count, needed, null, null, tail, [], o.ZThreshold, false,
                $"Not enough history yet: {latenciesMs.Count} of {needed} readings.");
        }

        double mean, std;
        if (string.Equals(o.Baseline, "ewma", StringComparison.OrdinalIgnoreCase))
        {
            // EWMA mean and variance over everything except the newest k readings.
            mean = latenciesMs[0];
            double variance = 0;
            for (int i = 1; i < latenciesMs.Count - k; i++)
            {
                double diff = latenciesMs[i] - mean;
                double incr = o.Alpha * diff;
                mean += incr;
                variance = (1 - o.Alpha) * (variance + diff * incr);
            }
            std = Math.Sqrt(variance);
        }
        else
        {
            // Median and median absolute deviation (scaled by 1.4826 so it matches a standard deviation on
            // normal data) over the last BaselineWindow readings before the newest k. Up to half of those
            // readings can be extreme without moving either figure, so one bad episode does not blind the detector.
            int end = latenciesMs.Count - k;
            int begin = Math.Max(0, end - o.BaselineWindow);
            var baseline = new double[end - begin];
            for (int i = begin; i < end; i++) baseline[i - begin] = latenciesMs[i];

            mean = Median(baseline);
            var deviations = new double[baseline.Length];
            for (int i = 0; i < baseline.Length; i++) deviations[i] = Math.Abs(baseline[i] - mean);
            std = Median(deviations) * 1.4826;
        }

        // Floors stop a very steady link (tiny spread) from alerting on trivial changes.
        std = Math.Max(std, Math.Max(o.MinStdMs, o.RelativeStdFloor * mean));

        var recent = new double[k];
        var z = new double[k];
        for (int i = 0; i < k; i++)
        {
            recent[i] = latenciesMs[latenciesMs.Count - k + i];
            z[i] = (recent[i] - mean) / std;
        }

        int above = z.Count(v => v >= o.ZThreshold);
        bool triggered = above == k;
        string reason = triggered
            ? $"Abnormal: all {k} recent readings are at least {o.ZThreshold:0.#} standard deviations above baseline."
            : $"Normal: {above} of {k} recent readings are above the threshold (all {k} are needed).";

        return new Diagnosis(latenciesMs.Count, needed, mean, std, recent, z, o.ZThreshold, triggered, reason);
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        int n = values.Length;
        return n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) / 2.0;
    }

    /// <summary>Returns a result only when the detector would raise an alert.</summary>
    public static AnomalyResult? Evaluate(IReadOnlyList<double> latenciesMs, AnalysisOptions o)
    {
        var d = Diagnose(latenciesMs, o);
        if (!d.Triggered) return null;

        double avgZ = d.ZScores.Average();
        string level = avgZ >= 6 ? "High" : avgZ >= 4 ? "Medium" : "Low";
        return new AnomalyResult(
            d.BaselineMeanMs!.Value, d.BaselineStdMs!.Value, d.RecentMs, d.ZScores,
            avgZ, level, Math.Round(Math.Min(100, avgZ * 15), 1));
    }
}

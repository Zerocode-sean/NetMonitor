using System.Globalization;
using System.Text;

namespace NetMonitor.Analysis;

/// <summary>
/// Measures the latency detector against synthetic traces with KNOWN faults, so precision, recall,
/// false-alarm rate and detection delay can be reported with numbers instead of impressions.
///
/// Run with:  dotnet run -- --evaluate     (prints two tables and writes evaluation.csv)
///
/// Each trace is a long run of scans (one per minute) with a fault injected roughly every 200 scans and an
/// isolated one-scan 10x spike between faults. A spike is noise, not a fault, so any alert near one is
/// counted as a false alarm. The detector sees the trace one scan at a time, exactly as in production,
/// including a 10-minute cooldown. Traces use a fixed seed, so results are repeatable.
/// </summary>
public static class Evaluation
{
    private const int Scans = 20_000;          // about 14 days at one scan per minute
    private const int Warmup = 300;            // fault-free scans at the start, to build a baseline
    private const int FaultDuration = 8;       // scans
    private const int AlertLag = 6;            // an alert this many scans after a fault ends still counts as catching it
    private const double ScansPerDay = 1440;   // assumes a 60 s scan interval
    private const int Seed = 42;

    private sealed record Profile(string Name, Func<Random, double> Sample);
    private sealed record Fault(string Name, Func<int, double> Factor);
    private sealed record Window(int Start, int End);   // End is inclusive

    private sealed record Result(int Faults, int Detected, int Alerts, int FalseAlarms, int SpikeAlerts, double? MedianDelay)
    {
        public double RecallPct => Faults == 0 ? 0 : 100.0 * Detected / Faults;
        public double? PrecisionPct => Alerts == 0 ? null : 100.0 * (Alerts - FalseAlarms) / Alerts;
        public double FalseAlarmsPerDay => FalseAlarms / (Scans / ScansPerDay);
    }

    public static void Run()
    {
        var profiles = new[]
        {
            new Profile("Wired LAN (0.5 ms, low jitter)", r => Math.Max(0.1, 0.5 + 0.1 * Gauss(r))),
            new Profile("Wi-Fi/hotspot (20 ms, heavy tail)", r => Math.Exp(Math.Log(20) + 0.45 * Gauss(r)))
        };
        var faults = new[]
        {
            new Fault("Step 3x", _ => 3),
            new Fault("Step 5x", _ => 5),
            new Fault("Step 10x", _ => 10),
            new Fault("Ramp to 6x", t => 1 + 5.0 * (t + 1) / FaultDuration)
        };

        var defaults = new AnalysisOptions();
        var csv = new StringBuilder(
            "Table,Profile,Fault,ZThreshold,ConsecutiveSamples,Faults,Detected,RecallPct,Alerts,FalseAlarms," +
            "FalseAlarmsPerDay,PrecisionPct,MedianDelayScans,SpikeAlerts\n");

        Console.WriteLine("NetMonitor latency detector evaluation (synthetic traces, fixed seed)");
        Console.WriteLine($"{Scans} scans per trace (~{Scans / ScansPerDay:F0} days at 1 scan/min); a {FaultDuration}-scan fault about every 200 scans;");
        Console.WriteLine("an isolated 10x one-scan spike between faults counts as noise. This may take a little while...\n");

        // ---- Table 1: default settings against each fault type, for both baseline methods ----
        Console.WriteLine($"TABLE 1  z >= {defaults.ZThreshold}, {defaults.ConsecutiveSamples} consecutive readings; baseline method in brackets");
        PrintHeader();
        foreach (var method in new[] { "ewma", "median" })
        foreach (var p in profiles)
        foreach (var f in faults)
        {
            var o = new AnalysisOptions { Baseline = method };
            var r = Simulate(p, f, o);
            PrintRow(p.Name, $"{f.Name} [{method}]", r);
            csv.AppendLine(CsvRow($"defaults-{method}", p.Name, f.Name, o, r));
        }

        // ---- Table 2: how the settings trade sensitivity against false alarms ----
        var step5 = faults[1];
        Console.WriteLine($"\nTABLE 2  settings sweep (median baseline) on '{step5.Name}' faults (higher z or more consecutive readings = fewer false alarms, slower and less sensitive)");
        PrintHeader("z / k");
        foreach (var p in profiles)
        foreach (var z in new[] { 2.0, 3.0, 4.0 })
        foreach (var k in new[] { 2, 3, 5 })
        {
            var o = new AnalysisOptions { ZThreshold = z, ConsecutiveSamples = k };
            var r = Simulate(p, step5, o);
            PrintRow(p.Name, $"z={z:0.#} k={k}", r);
            csv.AppendLine(CsvRow("sweep", p.Name, step5.Name, o, r));
        }

        // ---- Table 3: does the detector stay sharp after a severe episode? ----
        var wifi = profiles[1];
        Console.WriteLine($"\nTABLE 3  recovery after a flood: {wifi.Name}. A flood of extreme latency, 15 quiet scans, then a 5x fault");
        Console.WriteLine("         for 8 scans. % of trials in which that second fault is caught (200 trials each).");
        Console.WriteLine($"{"flood length (scans)",-22} {"ewma %",8} {"median %",9}");
        foreach (var floodLen in new[] { 0, 10, 40, 60 })
        {
            var (ewmaHit, trials) = CatchAfterFlood(wifi, floodLen, new AnalysisOptions { Baseline = "ewma" });
            var (medHit, _) = CatchAfterFlood(wifi, floodLen, new AnalysisOptions { Baseline = "median" });
            Console.WriteLine($"{floodLen,-22} {100.0 * ewmaHit / trials,8:F0} {100.0 * medHit / trials,9:F0}");
            foreach (var (method, hit) in new[] { ("ewma", ewmaHit), ("median", medHit) })
                csv.AppendLine(string.Join(',', "flood", $"\"{wifi.Name}\"", $"\"flood {floodLen} then 5x [{method}]\"",
                    defaults.ZThreshold.ToString(CultureInfo.InvariantCulture), defaults.ConsecutiveSamples,
                    trials, hit, (100.0 * hit / trials).ToString("F1", CultureInfo.InvariantCulture), "", "", "", "", "", ""));
        }

        RiskEvaluation.Run(csv);
        PresenceEvaluation.Run(csv);

        File.WriteAllText("evaluation.csv", csv.ToString());
        Console.WriteLine($"\nWrote {Path.GetFullPath("evaluation.csv")}");
        Console.WriteLine("Recall = faults caught / faults injected. Precision = alerts that matched a fault / all alerts.");
        Console.WriteLine("Faults 3x on a wired LAN (0.5 to 1.5 ms) are ignored on purpose: MinStdMs treats changes that small as noise.");
    }

    private static Result Simulate(Profile p, Fault f, AnalysisOptions o)
    {
        var rng = new Random(Seed);   // same seed for every configuration, so comparisons are fair
        var trace = new double[Scans];
        for (int i = 0; i < Scans; i++) trace[i] = p.Sample(rng);

        var windows = new List<Window>();
        var spikes = new List<int>();
        int pos = Warmup;
        while (true)
        {
            int gap = rng.Next(150, 251);
            int start = pos + gap;
            if (start + FaultDuration + AlertLag >= Scans) break;

            for (int t = 0; t < FaultDuration; t++) trace[start + t] *= f.Factor(t);
            windows.Add(new Window(start, start + FaultDuration + AlertLag));

            int spikeAt = pos + rng.Next(30, gap - 30);   // quiet part of the gap, away from both faults
            trace[spikeAt] *= 10;
            spikes.Add(spikeAt);

            pos = start + FaultDuration;
        }

        // Replay the trace one scan at a time, as the live scanner would.
        int maxWindow = o.HistoryHours * 60;
        int cooldownScans = o.CooldownMinutes;
        var history = new List<double>(maxWindow + 1);
        var alerts = new List<int>();
        int lastAlert = -1_000_000;
        for (int i = 0; i < Scans; i++)
        {
            history.Add(trace[i]);
            if (history.Count > maxWindow) history.RemoveAt(0);
            if (i - lastAlert < cooldownScans) continue;
            if (LatencyAnalyzer.Evaluate(history, o) is not null)
            {
                alerts.Add(i);
                lastAlert = i;
            }
        }

        int detected = 0;
        var delays = new List<int>();
        foreach (var w in windows)
        {
            int hit = alerts.FindIndex(a => a >= w.Start && a <= w.End);
            if (hit < 0) continue;
            detected++;
            delays.Add(alerts[hit] - w.Start);
        }

        int falseAlarms = alerts.Count(a => !windows.Any(w => a >= w.Start && a <= w.End));
        int spikeAlerts = alerts.Count(a => spikes.Any(s => a >= s && a <= s + AlertLag)
                                            && !windows.Any(w => a >= w.Start && a <= w.End));

        double? median = null;
        if (delays.Count > 0)
        {
            delays.Sort();
            median = delays[delays.Count / 2];
        }
        return new Result(windows.Count, detected, alerts.Count, falseAlarms, spikeAlerts, median);
    }

    private static (int Caught, int Trials) CatchAfterFlood(Profile p, int floodLen, AnalysisOptions o, int trials = 200)
    {
        int caught = 0;
        for (int t = 0; t < trials; t++)
        {
            var rng = new Random(Seed + t);
            var xs = new List<double>();
            for (int i = 0; i < 300; i++) xs.Add(p.Sample(rng));                                   // normal history
            for (int i = 0; i < floodLen; i++) xs.Add(p.Sample(rng) * (8 + 32 * rng.NextDouble())); // severe episode
            for (int i = 0; i < 15; i++) xs.Add(p.Sample(rng));                                    // short recovery

            bool hit = false;
            for (int i = 0; i < FaultDuration; i++)
            {
                xs.Add(p.Sample(rng) * 5);                                                          // a moderate fault
                if (LatencyAnalyzer.Evaluate(xs, o) is not null) hit = true;
            }
            if (hit) caught++;
        }
        return (caught, trials);
    }

    private static void PrintHeader(string label = "fault")
    {
        Console.WriteLine($"{"profile",-34} {label,-22} {"faults",6} {"recall%",8} {"alerts",7} {"falseAl",8} {"FA/day",7} {"prec%",7} {"delay",6} {"spike",6}");
    }

    private static void PrintRow(string profile, string label, Result r)
    {
        string prec = r.PrecisionPct is null ? "-" : r.PrecisionPct.Value.ToString("F0", CultureInfo.InvariantCulture);
        string delay = r.MedianDelay is null ? "-" : r.MedianDelay.Value.ToString("F0", CultureInfo.InvariantCulture);
        Console.WriteLine(
            $"{profile,-34} {label,-22} {r.Faults,6} {r.RecallPct,8:F1} {r.Alerts,7} {r.FalseAlarms,8} " +
            $"{r.FalseAlarmsPerDay,7:F2} {prec,7} {delay,6} {r.SpikeAlerts,6}");
    }

    private static string CsvRow(string table, string profile, string fault, AnalysisOptions o, Result r)
    {
        var inv = CultureInfo.InvariantCulture;
        return string.Join(',',
            table, $"\"{profile}\"", $"\"{fault}\"", o.ZThreshold.ToString(inv), o.ConsecutiveSamples.ToString(inv),
            r.Faults.ToString(inv), r.Detected.ToString(inv), r.RecallPct.ToString("F1", inv),
            r.Alerts.ToString(inv), r.FalseAlarms.ToString(inv), r.FalseAlarmsPerDay.ToString("F2", inv),
            r.PrecisionPct?.ToString("F1", inv) ?? "", r.MedianDelay?.ToString("F0", inv) ?? "",
            r.SpikeAlerts.ToString(inv));
    }

    // Box-Muller transform: a standard normal random number.
    private static double Gauss(Random r)
    {
        double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}

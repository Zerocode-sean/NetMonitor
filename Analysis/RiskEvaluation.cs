using System.Globalization;
using System.Text;

namespace NetMonitor.Analysis;

/// <summary>
/// Measures the fault-risk score on simulated devices that degrade and then fail: how often does it warn before the
/// failure, how many minutes ahead, and does it stay quiet on healthy devices? Assumes one scan per minute and a
/// Wi-Fi-like link (20 ms, heavy-tailed latency, an occasional single dropped ping). Fixed seed, so results repeat.
/// </summary>
public static class RiskEvaluation
{
    private const int Warmup = 120;      // healthy scans before the degradation starts
    private const int Trials = 200;
    private const int Seed = 7;
    private const int Interval = 60;     // seconds per scan

    private sealed record Scenario(string Name, int Degrade, Func<int, Random, (bool Up, double Latency, double Loss)> Step);

    public static void Run(StringBuilder csv)
    {
        var ro = new RiskOptions();
        var ao = new AnalysisOptions();
        var inv = CultureInfo.InvariantCulture;

        var scenarios = new[]
        {
            new Scenario("Latency ramps to 6x over 60 min", 60, (t, rng) =>
            {
                var h = Healthy(rng);
                return (true, h.Latency * (1 + 5.0 * (t + 1) / 60), h.Loss);
            }),
            new Scenario("Packet loss rises to 40% over 40 min", 40, (t, rng) => PacketLoss(0.4 * (t + 1) / 40, rng)),
            new Scenario("Flapping: 4 short outages in 40 min", 40, (t, rng) =>
            {
                var h = Healthy(rng);
                bool outage = t % 10 is >= 5 and < 8;
                return (!outage, h.Latency, h.Loss);
            }),
            new Scenario("Latency ramp and packet loss together", 60, (t, rng) =>
            {
                var l = PacketLoss(0.3 * (t + 1) / 60, rng);
                return (l.Up, l.Latency * (1 + 3.0 * (t + 1) / 60), l.Loss);
            }),
            new Scenario("Sudden failure, no warning signs", 0, (t, rng) => Healthy(rng))
        };

        Console.WriteLine($"\nTABLE 4  fault-risk score (Medium at {ro.MediumAt}, High at {ro.HighAt}). A device degrades, then fails.");
        Console.WriteLine($"         {Trials} trials each, one scan per minute, Wi-Fi-like link, {Warmup} healthy scans first.");
        Console.WriteLine($"{"scenario",-40} {"warned%",8} {"median warning",15} {"false-alarm trials%",20}");

        foreach (var s in scenarios)
        {
            var rng = new Random(Seed);
            int warned = 0, falseTrials = 0;
            var leads = new List<int>();
            for (int i = 0; i < Trials; i++)
            {
                var (alertAt, warmupFalse) = RunTrial(s, ro, ao, rng);
                if (warmupFalse) falseTrials++;
                if (alertAt is int at)
                {
                    warned++;
                    leads.Add(s.Degrade - at);
                }
            }
            double? median = null;
            if (leads.Count > 0)
            {
                leads.Sort();
                median = leads[leads.Count / 2];
            }
            string lead = median is null ? "-" : $"{median:F0} min before";
            Console.WriteLine($"{s.Name,-40} {100.0 * warned / Trials,8:F0} {lead,15} {100.0 * falseTrials / Trials,20:F1}");
            csv.AppendLine(string.Join(',', "risk", "\"Wi-Fi/hotspot\"", $"\"{s.Name}\"", "", "", Trials, warned,
                (100.0 * warned / Trials).ToString("F1", inv), "", falseTrials, "", "",
                median?.ToString("F0", inv) ?? "", ""));
        }

        var (alerts, days) = HealthyRun(ro, ao);
        Console.WriteLine($"\nHealthy device for {days:F0} days: {alerts} Medium-or-above alert(s) ({alerts / days:F2} per day, 30-minute cooldown).");
        Console.WriteLine("'Warned' = a Medium-or-above score before the device went down. A sudden failure with no warning signs cannot be predicted.");
        csv.AppendLine(string.Join(',', "risk-healthy", "\"Wi-Fi/hotspot\"", "\"Healthy 20 days\"", "", "", "", "", "", alerts, "", (alerts / days).ToString("F2", inv), "", "", ""));
    }

    private static (int? AlertAt, bool WarmupFalse) RunTrial(Scenario s, RiskOptions ro, AnalysisOptions ao, Random rng)
    {
        var dev = new SimDevice();
        bool warmupFalse = false;

        for (int i = 0; i < Warmup; i++)
        {
            var h = Healthy(rng);
            dev.Observe(i * (long)Interval, true, h.Latency, h.Loss);
            if (i >= 40 && ScoreOf(dev, i * (long)Interval, ro, ao) >= ro.MediumAt) warmupFalse = true;
        }

        int? alertAt = null;
        for (int t = 0; t < s.Degrade; t++)
        {
            long ts = (Warmup + t) * (long)Interval;
            var b = s.Step(t, rng);
            dev.Observe(ts, b.Up, b.Latency, b.Loss);
            // The live scorer only runs for devices that answered this scan.
            if (alertAt is null && b.Up && ScoreOf(dev, ts, ro, ao) >= ro.MediumAt) alertAt = t;
        }
        return (alertAt, warmupFalse);
    }

    private static (int Alerts, double Days) HealthyRun(RiskOptions ro, AnalysisOptions ao)
    {
        var rng = new Random(Seed);
        var dev = new SimDevice();
        int scans = 20 * 1440, alerts = 0, lastAlert = -1_000_000;
        for (int i = 0; i < scans; i++)
        {
            var h = Healthy(rng);
            dev.Observe(i * (long)Interval, true, h.Latency, h.Loss);
            if (i < 40 || i - lastAlert < ro.CooldownMinutes) continue;   // one scan per minute, so minutes = scans
            if (ScoreOf(dev, i * (long)Interval, ro, ao) >= ro.MediumAt)
            {
                alerts++;
                lastAlert = i;
            }
        }
        return (alerts, scans / 1440.0);
    }

    private static double ScoreOf(SimDevice dev, long nowTs, RiskOptions ro, AnalysisOptions ao) =>
        RiskScorer.Score(dev.Recent(400), dev.Events, nowTs, ro, ao).Score;

    /// <summary>A healthy Wi-Fi link: heavy-tailed latency around 20 ms and an occasional single dropped ping.</summary>
    private static (bool Up, double Latency, double Loss) Healthy(Random rng) =>
        (true, Math.Exp(Math.Log(20) + 0.45 * Gauss(rng)), rng.NextDouble() < 0.03 ? 100.0 / 3 : 0);

    /// <summary>Each of the 3 pings per scan is dropped with probability p; losing all 3 counts as a missed scan.</summary>
    private static (bool Up, double Latency, double Loss) PacketLoss(double p, Random rng)
    {
        var h = Healthy(rng);
        int dropped = 0;
        for (int i = 0; i < 3; i++)
            if (rng.NextDouble() < p) dropped++;
        return dropped == 3 ? (false, 0, 100) : (true, h.Latency, 100.0 * dropped / 3);
    }

    private static double Gauss(Random r)
    {
        double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    /// <summary>Mimics how the live app records a device: readings every scan, offline after 2 missed scans,
    /// and a back-online event carrying the outage length (dated from when the device was last seen up).</summary>
    private sealed class SimDevice
    {
        private bool _online = true;
        private int _misses;
        private long _lastSeen;
        private long _eventId;

        public List<ReadingDto> Readings { get; } = new();
        public List<EventDto> Events { get; } = new();

        public void Observe(long ts, bool up, double latency, double loss)
        {
            if (up)
            {
                if (!_online) Events.Add(new EventDto(++_eventId, 1, "sim", "0.0.0.0", ts, "CAME_ONLINE", ts - _lastSeen, null));
                _online = true;
                _misses = 0;
                _lastSeen = ts;
                Readings.Add(new ReadingDto(ts, "up", latency, loss, null, null, null));
            }
            else
            {
                _misses++;
                Readings.Add(new ReadingDto(ts, "down", null, 100, null, null, null));
                if (_online && _misses >= 2)
                {
                    _online = false;
                    Events.Add(new EventDto(++_eventId, 1, "sim", "0.0.0.0", ts, "WENT_OFFLINE", null, null));
                }
            }
        }

        public IReadOnlyList<ReadingDto> Recent(int n) =>
            Readings.Count <= n ? Readings : Readings.GetRange(Readings.Count - n, n);
    }
}

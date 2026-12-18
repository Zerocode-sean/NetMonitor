using System.Globalization;
using System.Text;

namespace NetMonitor.Analysis;

/// <summary>
/// Measures the presence forecast on simulated devices with known weekly routines. Each device is simulated for a
/// training period and then for 28 more days. The profile is learned from the training period only and then asked, for
/// every hour of the test period, "online or offline?". It is compared with two simple baselines that need no learning:
/// "same as an hour ago" and "same as this time yesterday".
///
/// It also tests the absence alert: outages of 2 hours are injected into devices that are normally on, and the table shows how
/// many were noticed and how many false alerts came from normal behaviour such as a day off. Fixed seeds, so results repeat.
/// </summary>
public static class PresenceEvaluation
{
    private const int TestDays = 28, Trials = 40;
    private static readonly string[] Kinds = { "office", "home", "server", "random" };

    private sealed record Sim(bool[] Online, bool[] Fault);

    public static void Run(StringBuilder csv)
    {
        var po = new PresenceOptions();
        var inv = CultureInfo.InvariantCulture;

        Console.WriteLine($"\nTABLE 5  presence forecast. Simulated devices, learned from N days then tested on {TestDays} more ({Trials} trials each).");
        Console.WriteLine("         office = weekdays about 08:00 to 18:00; home = evenings and weekends; server = always on; random = coin flip each hour.");
        Console.WriteLine("         pattern/1h/24h = share of hours predicted right, on the hours where a forecast exists. coverage = share of hours with a forecast.");
        Console.WriteLine($"{"device",-8} {"learned",8} {"coverage%",10} {"pattern%",9} {"1h ago%",8} {"24h ago%",9} {"outages caught%",16} {"false alerts",13}");

        foreach (var kind in Kinds)
        foreach (var learnDays in new[] { 3, 7, 14, 28 })
        {
            var r = Evaluate(kind, learnDays, po);
            string recall = r.Faults == 0 ? "-" : $"{100.0 * r.Caught / r.Faults:F0}";
            Console.WriteLine($"{kind,-8} {learnDays + " d",8} {r.Coverage,10:F0} {r.Pattern,9:F0} {r.OneHour,8:F0} {r.Yesterday,9:F0} {recall,16} {r.FalseAlerts,13:F1}");
            csv.AppendLine(string.Join(',', "presence", $"\"{kind}\"", $"\"learned {learnDays} d\"", "", "", r.Faults, r.Caught,
                r.Faults == 0 ? "" : (100.0 * r.Caught / r.Faults).ToString("F1", inv), "", "", r.FalseAlerts.ToString("F2", inv),
                r.Pattern.ToString("F1", inv), r.Coverage.ToString("F1", inv), ""));
        }
        Console.WriteLine("False alerts per 28 days. For 'office' they come from genuine days off, which look like an absence. 'random' stays quiet because it has no routine to break.");
        Console.WriteLine("With under about a week of history there are too few comparable hours, so the forecast abstains (coverage 0) instead of guessing.");
    }

    private sealed record Result(double Coverage, double Pattern, double OneHour, double Yesterday, int Faults, int Caught, double FalseAlerts);

    private static Result Evaluate(string kind, int learnDays, PresenceOptions po)
    {
        // Day 0 is a Monday at local midnight, so day index modulo 7 lines up with the profile's local weekday.
        long t0 = new DateTimeOffset(new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
        long total = 0, covered = 0, rightPattern = 0, rightHour = 0, rightYesterday = 0;
        int faults = 0, caught = 0, falseAlerts = 0;

        for (int trial = 0; trial < Trials; trial++)
        {
            var rng = new Random(500 + trial);
            var sim = Simulate(kind, learnDays + TestDays, rng);
            int trainHours = learnDays * 24, allHours = (learnDays + TestDays) * 24;

            var training = new List<HourObservation>(trainHours);
            for (int h = 0; h < trainHours; h++) training.Add(new HourObservation(t0 + h * 3600L, 60, sim.Online[h] ? 60 : 0));
            var profile = PresenceProfile.Build(training, po);

            PresenceExpectation? Expect(int h)
            {
                var local = DateTimeOffset.FromUnixTimeSeconds(t0 + h * 3600L).ToLocalTime();
                return profile.Expect(local.DayOfWeek, local.Hour, po);
            }

            int lastAlert = -99;
            for (int h = trainHours; h < allHours; h++)
            {
                total++;
                var e = Expect(h);
                bool truth = sim.Online[h];
                if (e is not null)
                {
                    covered++;
                    if ((e.Probability >= 0.5) == truth) rightPattern++;
                    if (sim.Online[h - 1] == truth) rightHour++;
                    if (sim.Online[h - 24] == truth) rightYesterday++;
                }
                // absence alert, at hourly granularity with a 2-hour cooldown
                if (e is not null && !truth && PresenceProfile.UsuallyOnline(e, po) && h - lastAlert >= 2)
                {
                    lastAlert = h;
                    if (!(sim.Fault[h] || (h > 0 && sim.Fault[h - 1]))) falseAlerts++;
                }
            }

            // each injected outage counts as caught if the alert rule would fire in any of its hours
            for (int h = trainHours; h < allHours;)
            {
                if (!sim.Fault[h]) { h++; continue; }
                int end = h;
                while (end < allHours && sim.Fault[end]) end++;
                faults++;
                for (int k = h; k < end; k++)
                {
                    var e = Expect(k);
                    if (e is not null && PresenceProfile.UsuallyOnline(e, po)) { caught++; break; }
                }
                h = end;
            }
        }

        double Pct(long part, long whole) => whole == 0 ? 0 : 100.0 * part / whole;
        return new Result(Pct(covered, total), Pct(rightPattern, covered), Pct(rightHour, covered), Pct(rightYesterday, covered),
                          faults, caught, (double)falseAlerts / Trials);
    }

    private static int Pick(Random r, params int[] options) => options[r.Next(options.Length)];

    private static Sim Simulate(string kind, int days, Random rng)
    {
        var online = new bool[days * 24];
        var fault = new bool[days * 24];
        for (int d = 0; d < days; d++)
        {
            int dow = d % 7;                 // 0 = Monday
            bool dayOff = false;
            var day = new bool[24];
            switch (kind)
            {
                case "office":
                    if (dow < 5)
                    {
                        if (rng.NextDouble() < 0.08) dayOff = true;
                        else
                        {
                            int arrive = Pick(rng, 7, 8, 8, 8, 9), leave = Pick(rng, 17, 18, 18, 19);   // chosen once per day
                            for (int h = arrive; h < leave; h++) day[h] = true;
                        }
                    }
                    break;
                case "home":
                    if (rng.NextDouble() < 0.15) dayOff = true;
                    else
                    {
                        int from = dow < 5 ? 18 + Pick(rng, 0, 0, 1) : 9 + Pick(rng, 0, 1, 2);
                        for (int h = from; h < 23; h++) day[h] = true;
                    }
                    break;
                case "server":
                    Array.Fill(day, true);
                    break;
                default:                     // random
                    for (int h = 0; h < 24; h++) day[h] = rng.NextDouble() < 0.5;
                    break;
            }

            // an injected 2-hour outage, only on devices that are normally on at that time
            var dayFault = new bool[24];
            if ((kind == "office" || kind == "server") && !dayOff && rng.NextDouble() < 0.10)
            {
                var starts = new List<int>();
                for (int h = 0; h < 23; h++) if (day[h] && day[h + 1]) starts.Add(h);
                if (starts.Count > 0)
                {
                    int s = starts[rng.Next(starts.Count)];
                    day[s] = day[s + 1] = false;
                    dayFault[s] = dayFault[s + 1] = true;
                }
            }
            for (int h = 0; h < 24; h++) { online[d * 24 + h] = day[h]; fault[d * 24 + h] = dayFault[h]; }
        }
        return new Sim(online, fault);
    }
}

namespace NetMonitor.Analysis;

/// <summary>How many readings a device had in one hour, and how many of them were 'up'.</summary>
public sealed record HourObservation(long HourStart, int Samples, int Up);

/// <summary>What a device usually does at one time of the week: the share of comparable hours it was online, the 95%
/// confidence range of that share, how many hours the estimate rests on, and which pooling produced it.</summary>
public sealed record PresenceExpectation(double Probability, double Lower, double Upper, int Observations, string Basis);

/// <summary>
/// A device's routine, learned from its history. Each past hour is one observation: online (at least half the readings
/// up) or offline. Observations are pooled at three levels, and the most specific level with enough data is used:
///   1. the same weekday and hour (for example Mondays at 09:00)
///   2. weekdays or weekends, same hour (most routines differ between working days and weekends)
///   3. the same hour across all days
/// Where no level has enough data the profile says nothing, rather than guessing.
/// </summary>
public sealed class PresenceProfile
{
    private readonly Dictionary<int, (int Up, int N)> _week = new();
    private readonly Dictionary<int, (int Up, int N)> _daytype = new();
    private readonly Dictionary<int, (int Up, int N)> _hour = new();

    /// <summary>Distinct calendar days that contributed at least one observation.</summary>
    public int DaysObserved { get; private set; }

    public static PresenceProfile Build(IEnumerable<HourObservation> observations, PresenceOptions o)
    {
        var profile = new PresenceProfile();
        var days = new HashSet<DateOnly>();
        foreach (var ob in observations)
        {
            if (ob.Samples < o.MinSamplesPerHour) continue;
            var local = DateTimeOffset.FromUnixTimeSeconds(ob.HourStart).ToLocalTime();
            bool on = ob.Up * 2 >= ob.Samples;
            bool weekend = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

            Add(profile._week, (int)local.DayOfWeek * 24 + local.Hour, on);
            Add(profile._daytype, (weekend ? 24 : 0) + local.Hour, on);
            Add(profile._hour, local.Hour, on);
            days.Add(DateOnly.FromDateTime(local.Date));
        }
        profile.DaysObserved = days.Count;
        return profile;
    }

    /// <summary>What this device usually does at the given weekday and hour, or null if there is not enough history.</summary>
    public PresenceExpectation? Expect(DayOfWeek day, int hour, PresenceOptions o)
    {
        bool weekend = day is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var levels = new (Dictionary<int, (int Up, int N)> Table, int Key, int Need, string Basis)[]
        {
            (_week, (int)day * 24 + hour, o.MinWeeklyObservations, "same weekday and hour"),
            (_daytype, (weekend ? 24 : 0) + hour, o.MinDaytypeObservations, weekend ? "weekends, same hour" : "weekdays, same hour"),
            (_hour, hour, o.MinDaytypeObservations, "same hour, all days")
        };
        foreach (var (table, key, need, basis) in levels)
        {
            if (!table.TryGetValue(key, out var a) || a.N < need) continue;
            var (lower, upper) = Wilson(a.Up, a.N);
            return new PresenceExpectation((double)a.Up / a.N, lower, upper, a.N, basis);
        }
        return null;
    }

    public static bool UsuallyOnline(PresenceExpectation e, PresenceOptions o) =>
        e.Probability >= o.ExpectedOnlineAt && e.Lower >= o.ConfidenceLower;

    public static bool UsuallyOffline(PresenceExpectation e, PresenceOptions o) =>
        e.Probability <= o.ExpectedOfflineAt && e.Upper <= o.ConfidenceUpper;

    private static void Add(Dictionary<int, (int Up, int N)> table, int key, bool on)
    {
        table.TryGetValue(key, out var a);
        table[key] = (a.Up + (on ? 1 : 0), a.N + 1);
    }

    /// <summary>95% Wilson score interval for k successes in n trials. Unlike the plain share, it stays wide when n is small, so
    /// "online in 4 of 4 hours" is not mistaken for a firm routine.</summary>
    private static (double Lower, double Upper) Wilson(int k, int n)
    {
        const double z = 1.96;
        double p = (double)k / n, d = 1 + z * z / n;
        double centre = (p + z * z / (2.0 * n)) / d;
        double margin = z * Math.Sqrt(p * (1 - p) / n + z * z / (4.0 * n * n)) / d;
        return (Math.Max(0, centre - margin), Math.Min(1, centre + margin));
    }
}

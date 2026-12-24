using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NetMonitor.Data;

namespace NetMonitor.Analysis;

/// <summary>One cell of a presence forecast. Probability is null when there is not enough history to say.</summary>
public sealed record PresenceCell(double? Probability, int Observations, string? Basis, long? Ts);

/// <summary>A device's routine for the dashboard: today's expectation, the next 24 hours, and the whole week
/// (168 cells, Sunday 00:00 first, one per hour).</summary>
public sealed record PresenceView(int DaysObserved, PresenceCell Now, IReadOnlyList<PresenceCell> NextHours, IReadOnlyList<PresenceCell> Week);

/// <summary>
/// Learns each device's weekly routine and raises an alert when behaviour breaks from it:
///   absence: offline for a while at a time when the device is usually online
///   unusual presence: online at a time when the device is usually offline
/// An alert needs a confident routine (see <see cref="PresenceProfile"/>), so devices without regular habits stay quiet.
/// </summary>
public sealed class PresenceMonitor(Store store, IOptions<PresenceOptions> options)
{
    private const string Kind = "PRESENCE";
    private readonly PresenceOptions _o = options.Value;
    private readonly ConcurrentDictionary<long, (long BuiltAt, PresenceProfile Profile)> _profiles = new();
    private long _watchingSince;

    public PresenceProfile ProfileFor(long deviceId, long nowTs)
    {
        if (_profiles.TryGetValue(deviceId, out var cached) && nowTs - cached.BuiltAt < _o.ProfileRefreshMinutes * 60L)
            return cached.Profile;
        var profile = PresenceProfile.Build(store.GetHourlyPresence(deviceId, nowTs / 3600 * 3600), _o);
        _profiles[deviceId] = (nowTs, profile);
        return profile;
    }

    /// <summary>Checks every device against its routine and records alerts. Returns the number raised.</summary>
    public int Run(long scanTs, string networkId)
    {
        // Time before this monitor started watching is not counted: after the app has been off, every device would
        // otherwise look as if it had been missing for hours.
        if (_watchingSince == 0) _watchingSince = scanTs;
        var local = DateTimeOffset.FromUnixTimeSeconds(scanTs).ToLocalTime();

        int raised = 0;
        foreach (var d in store.GetDevices().Where(d => d.NetworkId == networkId))   // devices on other networks are not here, which is not an absence
        {
            var expect = ProfileFor(d.Id, scanTs).Expect(local.DayOfWeek, local.Hour, _o);
            if (expect is null) continue;

            long observedMinutes = (scanTs - Math.Max(d.StatusSince, _watchingSince)) / 60;
            string type, summary, level;
            double score;

            if (d.Status == "offline" && observedMinutes >= _o.AbsenceMinutes && PresenceProfile.UsuallyOnline(expect, _o))
            {
                type = "ABSENCE";
                level = observedMinutes >= 4 * _o.AbsenceMinutes ? "High" : "Medium";
                score = expect.Probability * 100;
                summary = $"Usually online at this time ({expect.Probability:P0} of {expect.Observations} comparable hours: {expect.Basis}) but offline for {observedMinutes} min";
            }
            else if (d.Status == "online" && observedMinutes >= _o.UnusualPresenceMinutes && PresenceProfile.UsuallyOffline(expect, _o))
            {
                type = "UNUSUAL_PRESENCE";
                level = "Low";
                score = (1 - expect.Probability) * 100;
                summary = $"Online at an unusual time: it is usually offline now ({1 - expect.Probability:P0} of {expect.Observations} comparable hours: {expect.Basis})";
            }
            else continue;

            if (store.HasRecentPrediction(d.Id, Kind, scanTs - _o.CooldownMinutes * 60L)) continue;

            var details = JsonSerializer.Serialize(new
            {
                type, summary, expected = Math.Round(expect.Probability, 3), observations = expect.Observations,
                basis = expect.Basis, minutes = observedMinutes
            });
            store.InsertPrediction(d.Id, scanTs, Kind, Math.Round(score, 1), level, details);
            raised++;
        }
        return raised;
    }

    /// <summary>The routine, forecast and week map for one device (served at /api/devices/{id}/presence).</summary>
    public PresenceView View(long deviceId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var profile = ProfileFor(deviceId, now);

        PresenceCell Cell(DayOfWeek day, int hour, long? ts)
        {
            var e = profile.Expect(day, hour, _o);
            return new PresenceCell(e?.Probability, e?.Observations ?? 0, e?.Basis, ts);
        }

        var local = DateTimeOffset.FromUnixTimeSeconds(now).ToLocalTime();
        var week = new List<PresenceCell>(168);
        for (int day = 0; day < 7; day++)
            for (int hour = 0; hour < 24; hour++)
                week.Add(Cell((DayOfWeek)day, hour, null));

        var next = new List<PresenceCell>(24);
        for (int i = 1; i <= 24; i++)
        {
            long ts = (now / 3600 + i) * 3600;
            var t = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
            next.Add(Cell(t.DayOfWeek, t.Hour, ts));
        }
        return new PresenceView(profile.DaysObserved, Cell(local.DayOfWeek, local.Hour, now), next, week);
    }
}

using System.Collections.Concurrent;

namespace NetMonitor.Data;

public sealed class Store
{
    private readonly ConcurrentDictionary<string, DeviceDto> _devices = new(StringComparer.OrdinalIgnoreCase);
    private long _nextId = 0;

    public void Initialise()
    {
        // Placeholder for database bootstrap. Keep this method explicit so callers
        // do not need to change when persistence is wired in.
    }

    public void SaveScan(
        long startedAt,
        long finishedAt,
        string subnet,
        int hostsProbed,
        IReadOnlyList<HostResult> results,
        IReadOnlyDictionary<string, string> arp,
        int missesBeforeOffline)
    {
        var seenNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var host in results)
        {
            var mac = arp.TryGetValue(host.Ip, out var m) ? m : null;
            var key = string.IsNullOrWhiteSpace(mac) ? host.Ip : mac;
            seenNow.Add(key);

            var existing = _devices.TryGetValue(key, out var dto) ? dto : null;
            var status = host.IsUp ? "online" : "offline";
            var statusSince = existing is null || existing.status != status ? finishedAt : existing.StatusSince;

            if (existing is null)
            {
                var id = Interlocked.Increment(ref _nextId);
                _devices[key] = new DeviceDto(
                    id,
                    mac,
                    host.Ip,
                    label: host.Ip,
                    status,
                    statusSince,
                    LastSeen: finishedAt,
                    isRandomizedMac: false);
                continue;
            }

            _devices[key] = existing with
            {
                Mac = mac ?? existing.Mac,
                IP = host.Ip,
                status = status,
                StatusSince = statusSince,
                LastSeen = host.IsUp ? finishedAt : existing.LastSeen
            };
        }

        foreach (var pair in _devices.ToArray())
        {
            if (seenNow.Contains(pair.Key))
            {
                continue;
            }

            var device = pair.Value;
            if (finishedAt - device.LastSeen < missesBeforeOffline)
            {
                continue;
            }

            if (device.status != "offline")
            {
                _devices[pair.Key] = device with { status = "offline", StatusSince = finishedAt };
            }
        }
    }

    public void RollupAndPrune(int rawRetentionDays)
    {
        // No-op until durable storage is added.
    }

    public IReadOnlyCollection<DeviceDto> GetDevices() =>
        _devices.Values
            .OrderBy(d => d.status)
            .ThenBy(d => d.IP, StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

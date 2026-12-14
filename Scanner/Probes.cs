using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace NetMonitor.Scanner;

public static class SubnetEnumerator
{
    /// <summary>Yields usable host addresses of a CIDR block (excludes network and broadcast).</summary>
    public static IEnumerable<IPAddress> Hosts(string cidr)
    {
        var parts = cidr.Split('/');
        var prefix = int.Parse(parts[1]);
        if (prefix is < 22 or > 30)
            throw new ArgumentException("Subnet prefix must be between /22 and /30 to keep scans bounded.");

        uint ip = ToUInt(IPAddress.Parse(parts[0]));
        uint mask = uint.MaxValue << (32 - prefix);
        uint network = ip & mask;
        uint broadcast = network | ~mask;

        for (uint a = network + 1; a < broadcast; a++)
            yield return FromUInt(a);
    }

    /// <summary>Network address of <paramref name="ip"/> in CIDR form, e.g. 10.214.80.86 /24 -> 10.214.80.0/24.</summary>
    public static string ToCidr(IPAddress ip, int prefix)
    {
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        return $"{FromUInt(ToUInt(ip) & mask)}/{prefix}";
    }

    private static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt(uint a) =>
        new([(byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a]);
}

public static class PingProbe
{
    // Latency is timed with a Stopwatch around the send, because PingReply.RoundtripTime only has 1 ms
    // resolution (most LAN replies read 0 or 1). The figure includes a little local overhead, but it is
    // consistent from scan to scan, which is what anomaly detection needs.
    public static async Task<(int Sent, int Ok, double? AvgMs)> RunAsync(
        IPAddress ip, int count, int timeoutMs, CancellationToken ct)
    {
        using var ping = new Ping();
        int ok = 0;
        double total = 0;

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                long started = Stopwatch.GetTimestamp();
                var reply = await ping.SendPingAsync(ip, timeoutMs);
                if (reply.Status == IPStatus.Success)
                {
                    ok++;
                    total += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
            }
            catch (PingException) { /* unreachable / blocked: counts as lost */ }
        }
        return (count, ok, ok > 0 ? total / ok : null);
    }
}

public static class PortProbe
{
    public static async Task<PortResult> CheckAsync(IPAddress ip, int port, int timeoutMs, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        using var client = new TcpClient();
        var sw = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(ip, port, timeout.Token);
            return new PortResult(port, Open: true, Alive: true, sw.Elapsed.TotalMilliseconds);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            // A refusal (RST) means something answered. HostResult.IsUpGiven only trusts it for addresses on our own
            // segment (present in the ARP table), because a gateway or firewall can refuse on behalf of absent hosts.
            return new PortResult(port, Open: false, Alive: true, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Timeout or unreachable. Note: firewalls that silently drop look identical to "host down".
            return new PortResult(port, Open: false, Alive: false, 0);
        }
    }
}

public static class HostProber
{
    public static async Task<HostResult> ProbeAsync(IPAddress ip, ScannerOptions o, CancellationToken ct)
    {
        var ping = PingProbe.RunAsync(ip, o.PingsPerHost, o.PingTimeoutMs, ct);
        var ports = Task.WhenAll(o.Ports.Select(p => PortProbe.CheckAsync(ip, p, o.PortTimeoutMs, ct)));
        await Task.WhenAll(ping, ports);

        var (sent, ok, avg) = ping.Result;
        var portResults = ports.Result;

        // If ICMP is blocked, fall back to the fastest TCP connect time as a latency signal.
        double? latency = avg ?? portResults.Where(p => p.Open).Select(p => (double?)p.Ms).Min();

        return new HostResult(ip.ToString(), sent, ok, latency, portResults);
    }
}

public static class ArpReader
{
    /// <summary>IP -> lowercase MAC (aa:bb:cc:dd:ee:ff) from the OS ARP cache.
    /// Only meaningful for hosts on the same L2 segment, and best read right after a sweep.</summary>
    public static IReadOnlyDictionary<string, string> Read()
    {
        var map = new Dictionary<string, string>();
        try
        {
            if (OperatingSystem.IsLinux()) ReadLinux(map);
            else ReadArpCommand(map); // Windows / macOS
        }
        catch (Exception) { /* no ARP data this scan; devices fall back to ip: keys */ }
        return map;
    }

    private static void ReadLinux(Dictionary<string, string> map)
    {
        // Columns: IP address, HW type, Flags, HW address, Mask, Device
        foreach (var line in File.ReadLines("/proc/net/arp").Skip(1))
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 4 && p[2] == "0x2" && p[3] != "00:00:00:00:00:00")
                map[p[0]] = p[3].ToLowerInvariant();
        }
    }

    private static readonly Regex ArpLine = new(
        @"(\d{1,3}(?:\.\d{1,3}){3})\)?\s+(?:at\s+)?([0-9a-fA-F]{1,2}(?:[:-][0-9a-fA-F]{1,2}){5})",
        RegexOptions.Compiled);

    private static void ReadArpCommand(Dictionary<string, string> map)
    {
        var psi = new ProcessStartInfo("arp", "-a")
        {
            RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();

        foreach (Match m in ArpLine.Matches(output))
            map[m.Groups[1].Value] = NormaliseMac(m.Groups[2].Value);
    }

    // macOS prints octets without leading zeros; Windows uses '-' separators.
    private static string NormaliseMac(string raw) =>
        string.Join(':', raw.Split(':', '-').Select(o => o.PadLeft(2, '0'))).ToLowerInvariant();
}

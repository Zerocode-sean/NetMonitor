using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using NetMonitor.Data;

namespace NetMonitor.Research;

/// <summary>
/// Automated checks of the research export, run with:  dotnet run -- --check-export
/// They build a throwaway database full of recognisable addresses, names and MACs, export it, and verify that none of them
/// can be found in the output, that device codes behave, that the consent gate holds and that the file is well formed.
/// </summary>
public static class ExportCheck
{
    private const string NetId = "10.9.8.0/24|10.9.8.1";
    private const string MacOne = "aa:bb:cc:dd:ee:01", MacTwo = "00:11:22:33:44:55";

    public static void Run()
    {
        int failures = 0;
        void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? ": " + detail : "")}");
            if (!ok) failures++;
        }

        string path = Path.Combine(Path.GetTempPath(), $"netmonitor-export-check-{Guid.NewGuid():N}.db");
        try
        {
            var scanner = Options.Create(new ScannerOptions { DbPath = path });
            var store = new Store(scanner);
            store.Initialise();

            long t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 4 * 3600;
            for (int i = 0; i < 120; i++)             // two hours of one-minute scans; the second device is missing for 20 of them
            {
                var hosts = new List<HostResult> { new("10.9.8.7", 3, 3, 4.0 + i % 7, Array.Empty<PortResult>()) };
                var arp = new Dictionary<string, string> { ["10.9.8.7"] = MacOne };
                if (i < 40 || i >= 60)
                {
                    hosts.Add(new("10.9.8.8", 3, 3, 6.0, Array.Empty<PortResult>()));
                    arp["10.9.8.8"] = MacTwo;
                }
                store.SaveScan(t0 + i * 60, t0 + i * 60 + 5, "10.9.8.0/24", 254, hosts, arp, 2, NetId, 10, "wifi");
            }
            using (var raw = new SqliteConnection($"Data Source={path}"))
            {
                raw.Open();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = "UPDATE devices SET label='CEO laptop', hostname='ceo-pc' WHERE device_key=$k";
                cmd.Parameters.AddWithValue("$k", MacOne);
                cmd.ExecuteNonQuery();
            }
            long firstId = store.GetDevices().First(d => d.Mac == MacOne).Id;
            store.InsertPrediction(firstId, t0 + 3000, "FAULT_RISK", 45.0, "Medium", "{\"summary\":\"10.9.8.7 lost packets\"}");

            var identity = new InstallIdentity(store);
            var exporter = new ResearchExport(store, identity, scanner, Options.Create(new AnalysisOptions()), Options.Create(new RiskOptions()));
            long exportAt = t0 + 7800;
            string Export(int? maxRows = null)
            {
                using var ms = new MemoryStream();
                exporter.Write(ms, 7, maxRows, exportAt);
                return Encoding.UTF8.GetString(ms.ToArray());
            }

            string text = Export();
            JsonDocument doc;
            try { doc = JsonDocument.Parse(text); }
            catch (JsonException e) { Console.WriteLine($"FAIL  the export is not valid JSON: {e.Message}"); Environment.ExitCode = 1; return; }
            var root = doc.RootElement;

            Check("valid JSON with schema version 1.0", root.GetProperty("schemaVersion").GetString() == "1.0");

            var forbidden = new[] { "10.9.8.7", "10.9.8.8", "10.9.8.0", "10.9.8.1", MacOne, MacTwo, "aabbccddee01", "001122334455",
                                    "CEO laptop", "ceo-pc", "netmonitor-export-check", "lost packets" };
            var leaked = forbidden.Where(f => text.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
            Check("no address, MAC, name, path or alert text appears in the export", leaked.Count == 0, leaked.Count == 0 ? "" : "found: " + string.Join(", ", leaked));
            Check("nothing in it looks like an IPv4 address or a MAC",
                !Regex.IsMatch(text, @"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b") && !Regex.IsMatch(text, @"(?i)\b([0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b"));

            var counts = root.GetProperty("counts");
            Check("both devices and the network are present", counts.GetProperty("devices").GetInt32() == 2 && counts.GetProperty("networks").GetInt32() == 1);
            Check("5-minute summaries exist and are consistent", counts.GetProperty("series").GetInt64() > 0 &&
                root.GetProperty("series").EnumerateArray().All(r => r.GetProperty("up").GetInt32() <= r.GetProperty("n").GetInt32()));
            var types = root.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
            Check("outage events are exported", types.Contains("WENT_OFFLINE") && types.Contains("CAME_ONLINE"), string.Join(", ", types.Distinct()));
            Check("the alert is exported without its text", counts.GetProperty("alerts").GetInt32() == 1 &&
                root.GetProperty("alerts")[0].GetProperty("level").GetString() == "Medium" && !root.GetProperty("alerts")[0].TryGetProperty("summary", out _));
            Check("network kind is recorded", root.GetProperty("networks")[0].GetProperty("kind").GetString() == "wifi");

            string firstCode = root.GetProperty("devices")[0].GetProperty("id").GetString()!;
            string again = JsonDocument.Parse(Export()).RootElement.GetProperty("devices")[0].GetProperty("id").GetString()!;
            Check("a device keeps the same code on this installation", firstCode == again);

            var preview = JsonDocument.Parse(Export(maxRows: 5)).RootElement;
            Check("the preview is cut to five rows per list", preview.GetProperty("series").GetArrayLength() <= 5 && preview.GetProperty("counts").GetProperty("truncated").GetBoolean());

            // consent gate
            var research = new ResearchService(store, identity, exporter, Options.Create(new ResearchOptions { ContactEmail = "research@example.org" }));
            Check("no download before consent", research.Export(7) is null);
            research.SetConsent(true);
            var file = research.Export(7);
            bool fileOk = false;
            if (file is not null)
            {
                using var gz = new GZipStream(new MemoryStream(file), CompressionMode.Decompress);
                using var reader = new StreamReader(gz);
                fileOk = JsonDocument.Parse(reader.ReadToEnd()).RootElement.GetProperty("schema").GetString() == "netmonitor.export";
            }
            Check("download works after consent and is a valid compressed file", fileOk);
            research.SetConsent(false);
            Check("withdrawing consent stops downloads", research.Export(7) is null);

            var notConfigured = new ResearchService(store, identity, exporter, Options.Create(new ResearchOptions()));
            notConfigured.SetConsent(true);
            Check("sharing stays off until a contact address is set", !notConfigured.Status().Enabled && notConfigured.Export(7) is null);

            string oldInstall = root.GetProperty("install").GetProperty("id").GetString()!;
            identity.Reset();
            var after = JsonDocument.Parse(Export()).RootElement;
            Check("resetting the installation code changes every code",
                after.GetProperty("install").GetProperty("id").GetString() != oldInstall && after.GetProperty("devices")[0].GetProperty("id").GetString() != firstCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
            {
                try { File.Delete(f); } catch (IOException) { /* temp file */ }
            }
        }

        Console.WriteLine(failures == 0 ? "\nAll export checks passed." : $"\n{failures} export check(s) FAILED.");
        Environment.ExitCode = failures == 0 ? 0 : 1;
    }
}

using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Options;
using NetMonitor.Data;

namespace NetMonitor.Research;

public sealed record ResearchStatus(
    bool Enabled, string ProjectName, string? ContactEmail, string SendInstructions, string RetentionNote,
    bool ConsentGranted, long? ConsentAt, string TextVersion, string InstallId, string SchemaVersion,
    IReadOnlyList<string> Included, IReadOnlyList<string> NeverIncluded, IReadOnlyList<string> Notes);

public sealed record ResearchPreview(ResearchExport.Summary Summary, string Excerpt);

/// <summary>
/// Consent, preview and download for sharing data with the research project. NetMonitor never sends anything itself: the
/// person reviews a preview, agrees, downloads a file, and decides whether to send it. Nothing can be downloaded without
/// consent, or before the publisher has set a contact address.
/// </summary>
public sealed class ResearchService(Store store, InstallIdentity identity, ResearchExport exporter, IOptions<ResearchOptions> options)
{
    /// <summary>Bump when the consent wording changes, so earlier consent is not taken to cover new wording.</summary>
    public const string TextVersion = "1";

    private static readonly string[] Included =
    {
        "How well each device's network connection worked, in 5-minute summaries: whether it answered, how fast, and how many packets were lost",
        "When devices went offline and came back, and for how long",
        "The alerts NetMonitor raised, and your \"real problem\" or \"false alarm\" verdict if you gave one",
        "NetMonitor's settings, your operating system type, your time zone offset and whether the network is Wi-Fi or wired",
        "A random installation code, and a random code for each device and network"
    };

    private static readonly string[] NeverIncluded =
    {
        "IP addresses or MAC addresses",
        "Device names, labels or the names of your networks",
        "Open ports, or anything you typed into NetMonitor",
        "The text of alerts"
    };

    private static readonly string[] Notes =
    {
        "Nothing is sent by NetMonitor. You download a file and decide whether to send it.",
        "Device and network codes are made with a secret that stays on your computer, so they cannot be turned back into addresses or matched with the same device on another installation.",
        "Even without names, the times a device is online can reveal people's routines. Share only if you are allowed to share data about this network, and tell the people who use it.",
        "You can withdraw consent here at any time. To have data you already sent deleted, send your installation code to the contact address."
    };

    private ResearchOptions O => options.Value;

    /// <summary>Sharing is available only once the publisher has said who is responsible and how to reach them.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(O.ContactEmail);

    public ResearchStatus Status()
    {
        bool granted = store.GetSetting("consent_research") == "granted" && store.GetSetting("consent_text_version") == TextVersion;
        long? at = long.TryParse(store.GetSetting("consent_at"), out var t) ? t : null;
        return new ResearchStatus(Enabled, O.ProjectName, string.IsNullOrWhiteSpace(O.ContactEmail) ? null : O.ContactEmail, O.SendInstructions,
            O.RetentionNote, granted && Enabled, granted ? at : null, TextVersion, identity.Id, ResearchExport.SchemaVersion, Included, NeverIncluded, Notes);
    }

    public void SetConsent(bool granted)
    {
        if (granted && !Enabled) return;
        store.SetSetting("consent_research", granted ? "granted" : "revoked");
        store.SetSetting("consent_text_version", TextVersion);
        store.SetSetting("consent_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
    }

    /// <summary>What an export would contain, plus the first few rows exactly as they would be written.</summary>
    public ResearchPreview Preview(int days)
    {
        using var ms = new MemoryStream();
        exporter.Write(ms, days, maxRows: 5);
        return new ResearchPreview(exporter.Summarise(days), Encoding.UTF8.GetString(ms.ToArray()));
    }

    /// <summary>The export as a compressed file, or null if consent has not been given.</summary>
    public byte[]? Export(int days)
    {
        if (!Status().ConsentGranted) return null;
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            exporter.Write(gz, days);
        return ms.ToArray();
    }

    public string FileName() => $"netmonitor-export-{identity.Id[..8]}-{DateTime.UtcNow:yyyyMMdd}.json.gz";
}

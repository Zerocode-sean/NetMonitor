namespace NetMonitor.Scanner;

/// <summary>The network the scanner is currently on, shared with the web API. An id looks like "10.0.0.0/24|10.0.0.1"
/// (subnet and gateway), so each network a computer visits is kept apart. Null until the first scan starts.</summary>
public sealed class NetworkState
{
    private volatile string? _id;

    public string? Id
    {
        get => _id;
        set => _id = value;
    }

    public string? Subnet => _id?.Split('|')[0];

    private volatile string? _linkType;

    /// <summary>"wifi", "wired", "other" or "unknown": how this computer is connected to the network.</summary>
    public string? LinkType
    {
        get => _linkType;
        set => _linkType = value;
    }
}

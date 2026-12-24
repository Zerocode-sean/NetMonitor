using System.Security.Cryptography;
using System.Text;
using NetMonitor.Data;

namespace NetMonitor.Research;

/// <summary>
/// A random identity for this installation, created on first use and kept in the local database. It is not derived from the
/// computer, the user or the network. The secret salt never leaves the machine: it is used to turn device and network
/// identifiers into codes that are stable for this installation but cannot be turned back into a MAC address, and cannot be
/// matched with the same device seen by a different installation.
/// </summary>
public sealed class InstallIdentity(Store store)
{
    private readonly object _lock = new();
    private string? _id;
    private byte[]? _salt;

    public string Id { get { Ensure(); return _id!; } }

    /// <summary>A short code for an identifier (a MAC address, a network id), the same every time on this installation.</summary>
    public string Code(string kind, string value)
    {
        Ensure();
        var bytes = HMACSHA256.HashData(_salt!, Encoding.UTF8.GetBytes($"{kind}:{value}"));
        return $"{kind}_{Convert.ToHexString(bytes)[..16].ToLowerInvariant()}";
    }

    /// <summary>Starts a new identity. Exports made afterwards cannot be linked to earlier ones.</summary>
    public void Reset()
    {
        lock (_lock) { Create(); }
    }

    private void Ensure()
    {
        lock (_lock)
        {
            if (_id is not null) return;
            var id = store.GetSetting("install_id");
            var salt = store.GetSetting("install_salt");
            if (id is null || salt is null) { Create(); return; }
            _id = id;
            _salt = Convert.FromBase64String(salt);
        }
    }

    private void Create()
    {
        _id = Guid.NewGuid().ToString("N");
        _salt = RandomNumberGenerator.GetBytes(32);
        store.SetSetting("install_id", _id);
        store.SetSetting("install_salt", Convert.ToBase64String(_salt));
        store.SetSetting("install_created", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
    }
}

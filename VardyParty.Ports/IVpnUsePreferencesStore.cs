namespace VardyParty.Ports;

/// <summary>
/// Persists this device's "Use VPN" choice. Unlike DoH (whose stored value is
/// left untouched while VPN is on), a watcher that turns VPN off persists
/// "off" here so the 5s poll does not silently re-adopt the shared exit on
/// the next tick or after a restart. Turning the switch on clears it.
/// Heads plug in MAUI Preferences or a file; tests use in-memory.
/// </summary>
public interface IVpnUsePreferencesStore
{
    /// <summary>Saved value, or TRUE when nothing was ever saved (adopt by default).</summary>
    bool LoadUseVpn();

    void SaveUseVpn(bool enabled);
}

/// <summary>Non-persistent store (tests / heads without storage). Default ON.</summary>
public sealed class InMemoryVpnUsePreferencesStore : IVpnUsePreferencesStore
{
    private bool? _enabled;

    public bool LoadUseVpn() => _enabled ?? true;

    public void SaveUseVpn(bool enabled) => _enabled = enabled;
}

/// <summary>JSON-file store for the "Use VPN" choice (Linux desktop head).</summary>
public sealed class FileVpnUsePreferencesStore : IVpnUsePreferencesStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public FileVpnUsePreferencesStore(string path) =>
        _path = path ?? throw new ArgumentNullException(nameof(path));

    public bool LoadUseVpn()
    {
        lock (_gate)
        {
            return Load().UseVpn;
        }
    }

    public void SaveUseVpn(bool enabled)
    {
        lock (_gate)
        {
            var model = Load();
            model.UseVpn = enabled;
            Save(model);
        }
    }

    private Model Load()
    {
        try
        {
            if (!File.Exists(_path)) return new Model();
            return System.Text.Json.JsonSerializer.Deserialize<Model>(File.ReadAllText(_path)) ?? new Model();
        }
        catch
        {
            return new Model();
        }
    }

    private void Save(Model model)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_path, System.Text.Json.JsonSerializer.Serialize(model));
        }
        catch
        {
            // Persistence loss must never break the VPN toggle.
        }
    }

    private sealed class Model
    {
        public bool UseVpn { get; set; } = true;
    }
}

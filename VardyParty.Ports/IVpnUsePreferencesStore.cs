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
    /// <summary>
    /// The user's saved choice, or <see langword="null"/> when none was ever made. Never
    /// default to on here: with no choice the coordinator turns "Use VPN" on only while a
    /// working VPN profile exists, so a device without one is never routed through a VPN.
    /// </summary>
    bool? LoadUseVpn();

    void SaveUseVpn(bool enabled);

    /// <summary>The viewer picked a VPN profile by hand, so it is not moved to the recommended server.</summary>
    bool LoadServerPickedByHand() => false;

    void SaveServerPickedByHand(bool pickedByHand)
    {
    }
}

/// <summary>Non-persistent store (tests / heads without storage). No choice until one is saved.</summary>
public sealed class InMemoryVpnUsePreferencesStore : IVpnUsePreferencesStore
{
    private bool? _enabled;

    public bool? LoadUseVpn() => _enabled;

    public void SaveUseVpn(bool enabled) => _enabled = enabled;

    private bool _pickedByHand;

    public bool LoadServerPickedByHand() => _pickedByHand;

    public void SaveServerPickedByHand(bool pickedByHand) => _pickedByHand = pickedByHand;
}

/// <summary>JSON-file store for the "Use VPN" choice (Linux desktop head).</summary>
public sealed class FileVpnUsePreferencesStore : IVpnUsePreferencesStore
{
    private readonly string _path;
    private readonly Action<string, Exception>? _onError;
    private readonly object _gate = new();

    public FileVpnUsePreferencesStore(string path, Action<string, Exception>? onError = null)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _onError = onError;
    }

    public bool? LoadUseVpn()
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

    public bool LoadServerPickedByHand()
    {
        lock (_gate)
        {
            return Load().ServerPickedByHand;
        }
    }

    public void SaveServerPickedByHand(bool pickedByHand)
    {
        lock (_gate)
        {
            var model = Load();
            model.ServerPickedByHand = pickedByHand;
            Save(model);
        }
    }

    private Model Load()
    {
        try
        {
            if (!File.Exists(_path)) return new Model { UseVpn = null };
            return System.Text.Json.JsonSerializer.Deserialize<Model>(File.ReadAllText(_path))
                ?? new Model { UseVpn = false };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // An existing file that cannot be read or parsed fails safe to off
            // so a torn write cannot silently re-adopt a broken exit.
            LogError($"Failed to read VPN use preference from '{_path}'.", ex);
            return new Model { UseVpn = false };
        }
    }

    private void Save(Model model)
    {
        string? tempPath = null;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var targetDir = string.IsNullOrEmpty(dir) ? "." : dir;
            tempPath = Path.Combine(targetDir, $"{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, System.Text.Json.JsonSerializer.Serialize(model));
            File.Move(tempPath, _path, overwrite: true);
            tempPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Persistence loss must never break the VPN toggle.
            LogError($"Failed to save VPN use preference to '{_path}'.", ex);
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                    LogError($"Failed to clean up temporary VPN preference file '{tempPath}'.", cleanupEx);
                }
            }
        }
    }

    private void LogError(string message, Exception ex)
    {
        System.Diagnostics.Trace.TraceWarning($"{message} {ex.GetType().Name}: {ex.Message}");
        _onError?.Invoke(message, ex);
    }

    private sealed class Model
    {
        public bool? UseVpn { get; set; }

        public bool ServerPickedByHand { get; set; }
    }
}

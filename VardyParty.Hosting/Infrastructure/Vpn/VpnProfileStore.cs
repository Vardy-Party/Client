using System.Text;

namespace VardyParty.Hosting;

/// <summary>
/// Stores this device's supplied Mullvad WireGuard configuration locally so
/// flipping VPN on again after restart does not require re-picking the file.
/// </summary>
public interface IVpnProfileStore
{
    Task<string?> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(string conf, CancellationToken cancellationToken = default);

    Task ClearAsync(CancellationToken cancellationToken = default);
}

public sealed class InMemoryVpnProfileStore : IVpnProfileStore
{
    private string? _conf;

    public Task<string?> LoadAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        return Task.FromResult(_conf);
    }

    public Task SaveAsync(string conf, CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        _conf = conf;
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        _conf = null;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Owner-only (0600 on Unix) file store for Linux desktop heads where MAUI
/// SecureStorage is unavailable.
/// </summary>
public sealed class FileVpnProfileStore(string path) : IVpnProfileStore
{
    public async Task<string?> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var text = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task SaveAsync(string conf, CancellationToken cancellationToken = default)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var options = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using var stream = new FileStream(path, options);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(conf), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Persistence failure must never stop the active tunnel.
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup failure.
        }

        return Task.CompletedTask;
    }
}

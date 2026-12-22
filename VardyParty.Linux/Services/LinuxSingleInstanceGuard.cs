using System;
using System.IO;
using System.Text;

namespace VardyParty.Linux.Services;

/// <summary>What happened when the Client asked to be the only instance for this config directory.</summary>
public enum LinuxSingleInstanceOutcome
{
    /// <summary>This process now holds the directory; keep the guard for the life of the process.</summary>
    Acquired,

    /// <summary>Another Client instance holds it: refuse to start (see the message).</summary>
    AlreadyRunning,

    /// <summary>The lock could not be made for another reason (unwritable directory): start anyway, it is not a second instance.</summary>
    Unavailable,
}

/// <summary>
/// Single-instance guard for the Linux Client (Client#226). Every instance in one user account shares the config directory
/// (vpn-use-preferences.json, local-service-pin.json, tokens, logs), so a second one made Use VPN flip by itself, caused
/// service-pin mismatches and replaced another instance's exit. The first instance holds an exclusive lock on a file in that
/// directory (released by the OS when the process ends, even if it crashes); a second instance in the same directory is
/// refused with a message saying how to run an isolated one (<c>XDG_CONFIG_HOME</c>). Avalonia-free so it is unit tested.
/// </summary>
public sealed class LinuxSingleInstanceGuard : IDisposable
{
    /// <summary>The lock file inside the config directory.</summary>
    public const string LockFileName = "instance.lock";

    /// <summary>Process exit code of a refused second instance.</summary>
    public const int SecondInstanceExitCode = 3;

    private const int SharingViolation = 32;

    private FileStream? _lock;

    private LinuxSingleInstanceGuard(FileStream stream) => _lock = stream;

    /// <summary>
    /// Take the guard for <paramref name="configDirectory"/> (the "VardyParty" folder under the user's config home, created
    /// if missing). <paramref name="message"/> is the text to show when the outcome is <see cref="LinuxSingleInstanceOutcome.AlreadyRunning"/>.
    /// </summary>
    public static LinuxSingleInstanceOutcome TryAcquire(string configDirectory, out LinuxSingleInstanceGuard? guard, out string? message)
    {
        guard = null;
        message = null;
        string path;
        try
        {
            Directory.CreateDirectory(configDirectory);
            path = Path.Combine(configDirectory, LockFileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LinuxSingleInstanceOutcome.Unavailable;
        }

        try
        {
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            WritePid(stream);
            guard = new LinuxSingleInstanceGuard(stream);
            return LinuxSingleInstanceOutcome.Acquired;
        }
        catch (IOException ex)
        {
            // Exclusive open refused. A sharing violation (Windows reports it as HRESULT 32; on Linux the file can still be read
            // while the lock is held) means someone else holds it; any other failure is not a second instance and the Client
            // must still start.
            var readable = TryReadHolder(path, out var holderPid);
            if (!readable && (ex.HResult & 0xFFFF) != SharingViolation)
            {
                return LinuxSingleInstanceOutcome.Unavailable;
            }

            message = RefusalMessage(configDirectory, holderPid);
            return LinuxSingleInstanceOutcome.AlreadyRunning;
        }
        catch (UnauthorizedAccessException)
        {
            return LinuxSingleInstanceOutcome.Unavailable;
        }
    }

    /// <summary>The text shown to the user when a second instance is refused.</summary>
    public static string RefusalMessage(string configDirectory, int? holderPid)
    {
        var who = holderPid is { } pid ? $" (process {pid})" : string.Empty;
        return "Vardy Party is already running" + who + " with the config folder " + configDirectory + ". "
            + "Two instances in one folder overwrite each other's VPN, service and sign-in settings, so this one will not start. "
            + "Switch to the running window, or close it first. To run a second, separate instance for testing, give it its own "
            + "config home: XDG_CONFIG_HOME=/some/other/folder VardyPartyLinux";
    }

    /// <summary>Release the lock (the OS does it too when the process ends).</summary>
    public void Dispose()
    {
        _lock?.Dispose();
        _lock = null;
    }

    private static void WritePid(FileStream stream)
    {
        try
        {
            stream.SetLength(0);
            var bytes = Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
        catch (IOException)
        {
            // The pid is only for the message.
        }
    }

    private static bool TryReadHolder(string path, out int? pid)
    {
        pid = null;
        try
        {
            using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var text = new StreamReader(reader, Encoding.ASCII);
            if (int.TryParse(text.ReadToEnd().Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0)
            {
                pid = value;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

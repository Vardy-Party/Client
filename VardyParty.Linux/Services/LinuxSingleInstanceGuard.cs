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
///
/// <para>Limits: the guard does nothing (starts anyway) on a filesystem without flock, with a relative or empty config path
/// (HOME unset), when the folder cannot be written, and with <c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1</c>. Only an explicit
/// lock-contention failure refuses a start; every other failure is <see cref="LinuxSingleInstanceOutcome.Unavailable"/>.</para>
/// </summary>
public sealed class LinuxSingleInstanceGuard : IDisposable
{
    /// <summary>The lock file inside the config directory.</summary>
    public const string LockFileName = "instance.lock";

    /// <summary>Process exit code of a refused second instance.</summary>
    public const int SecondInstanceExitCode = 3;

    /// <summary>The pid file next to the lock; read without any lock, so the refused instance can name the holder.</summary>
    public const string PidFileName = "instance.pid";

    private const int WindowsSharingViolation = 32;

    // errno EWOULDBLOCK / EAGAIN on Linux: what .NET reports for a failed non-blocking flock on a FileShare.None open.
    private const int UnixWouldBlock = 11;

    private FileStream? _lock;

    private LinuxSingleInstanceGuard(FileStream stream) => _lock = stream;

    /// <summary>
    /// Take the guard for <paramref name="configDirectory"/> (the "VardyParty" folder under the user's config home, created
    /// if missing). <paramref name="message"/> is the text to show when the outcome is <see cref="LinuxSingleInstanceOutcome.AlreadyRunning"/>.
    /// </summary>
    public static LinuxSingleInstanceOutcome TryAcquire(string configDirectory, out LinuxSingleInstanceGuard? guard, out string? message, string? commandName = null)
    {
        guard = null;
        message = null;
        if (string.IsNullOrWhiteSpace(configDirectory) || !Path.IsPathRooted(configDirectory))
        {
            // HOME unset gives a relative path: a lock there would land in the working directory and guard nothing.
            return LinuxSingleInstanceOutcome.Unavailable;
        }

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
            guard = new LinuxSingleInstanceGuard(stream);
            WritePid(configDirectory);
            return LinuxSingleInstanceOutcome.Acquired;
        }
        catch (IOException ex) when (IsContention(ex))
        {
            message = RefusalMessage(configDirectory, ReadHolderPid(configDirectory), commandName ?? DefaultCommandName());
            return LinuxSingleInstanceOutcome.AlreadyRunning;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not lock contention (read-only file system, too many open files, permissions): not a second instance, so the
            // Client must still start.
            return LinuxSingleInstanceOutcome.Unavailable;
        }
    }

    /// <summary>
    /// True only for the failure of an exclusive open because another handle holds the lock: a sharing violation on Windows
    /// (HRESULT 32) or EWOULDBLOCK (errno 11) from the failed non-blocking flock on Unix.
    /// </summary>
    public static bool IsContention(IOException exception)
    {
        var code = exception.HResult & 0xFFFF;
        return code == WindowsSharingViolation || code == UnixWouldBlock;
    }

    /// <summary>The text shown to the user when a second instance is refused.</summary>
    public static string RefusalMessage(string configDirectory, int? holderPid, string commandName = "vardyparty")
    {
        var who = holderPid is { } pid ? $" (process {pid})" : string.Empty;
        return "Vardy Party is already running" + who + " with the config folder " + configDirectory + ". "
            + "Two instances in one folder overwrite each other's VPN, service and sign-in settings, so this one will not start. "
            + "Switch to the running window, or close it first. To run a second, separate instance for testing, give it its own "
            + "config home: XDG_CONFIG_HOME=/some/other/folder " + commandName;
    }

    /// <summary>Release the lock (the OS does it too when the process ends).</summary>
    public void Dispose()
    {
        _lock?.Dispose();
        _lock = null;
    }

    private static string DefaultCommandName()
    {
        var snap = Environment.GetEnvironmentVariable("SNAP_NAME");
        if (!string.IsNullOrWhiteSpace(snap))
        {
            return snap;
        }

        var name = Path.GetFileName(Environment.ProcessPath);
        return string.IsNullOrWhiteSpace(name) ? "vardyparty" : name;
    }

    // The pid lives in its own file, never in the locked one: on Unix .NET takes a shared flock for a reader too, which
    // conflicts with the holder's exclusive lock and made the pid unreadable.
    private static void WritePid(string configDirectory)
    {
        try
        {
            File.WriteAllText(Path.Combine(configDirectory, PidFileName), Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The pid is only for the message.
        }
    }

    // Only a pid whose process still exists is named; a stale pid file (crash, pid reuse aside) is left out.
    private static int? ReadHolderPid(string configDirectory)
    {
        try
        {
            var text = File.ReadAllText(Path.Combine(configDirectory, PidFileName)).Trim();
            if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid) && pid > 0)
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                return process.HasExited ? null : pid;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            // No pid file, or no such process.
        }

        return null;
    }
}
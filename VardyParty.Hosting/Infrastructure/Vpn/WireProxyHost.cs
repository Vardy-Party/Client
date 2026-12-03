using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace VardyParty.Hosting;

public interface IVpnTunnelProgram : IDisposable
{
    int HttpPort { get; }

    /// <summary>Raised when the tunnel process exits while running (not via StopAsync).</summary>
    event Action? ExitedUnexpectedly;

    Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken);

    Task StopAsync();
}

/// <summary>
/// Builds the userspace wireproxy config. The private key stays in that file
/// and is not included in errors.
/// </summary>
public static class WireProxyConfig
{
    public static string Build(string conf, int httpPort)
    {
        if (string.IsNullOrWhiteSpace(conf) || !conf.Contains("[Interface]", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Profile is not a WireGuard configuration.");
        }

        var body = conf.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        if (body.Contains("[http]", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("WireGuard profile already contains a proxy section.");
        }

        return body + "\n\n[http]\nBindAddress = 127.0.0.1:" + httpPort + "\n";
    }
}

/// <summary>
/// Starts the bundled userspace wireproxy binary for this device. Resolution order:
/// explicit platform override (e.g. Android <c>nativeLibraryDir/libwireproxy.so</c>),
/// <c>VARDY_WIREPROXY</c>, beside the app (<c>AppContext.BaseDirectory</c>), or PATH.
/// </summary>
public sealed class WireProxyHost : IVpnTunnelProgram
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(50);

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private readonly string? _binaryOverride;
    private readonly object _lifecycle = new();
    private Process? _process;
    private string? _directory;
    private CancellationTokenSource? _watchdogCts;
    private IntPtr _jobHandle;
    private int _stopped;

    public WireProxyHost(string? binaryOverride = null)
    {
        _binaryOverride = binaryOverride;
        // Belt-and-braces on top of the Windows Job Object: if the host
        // process exits normally, cancel the watchdog so the child is torn
        // down even when Dispose is never reached.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CancelWatchdog();
    }

    public int HttpPort { get; private set; }

    public event Action? ExitedUnexpectedly;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The tunnel process had already left.
        }

        lock (_lifecycle)
        {
            _watchdogCts?.Dispose();
            _watchdogCts = null;
        }
    }

    internal static string[] BuildArguments(string configPath) => ["-s", "-c", configPath];

    public async Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _stopped, 0);
        await StopAsync().ConfigureAwait(false);
        var binary = ResolveBinary();
        if (binary is null)
        {
            throw new InvalidOperationException("The WireGuard tunnel program was not found.");
        }

        var bindPort = ChooseAvailablePort(httpPort);
        var config = WireProxyConfig.Build(conf, bindPort);
        _directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var configPath = Path.Combine(_directory, "wireproxy.conf");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsAndroid())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using (var stream = new FileStream(configPath, options))
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(config), cancellationToken).ConfigureAwait(false);
        }

        EnsureExecutableOnUnix(binary);

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = binary,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = false,
                RedirectStandardOutput = false
            }
        };
        foreach (var arg in BuildArguments(configPath))
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        if (!process.Start())
        {
            await StopAsync().ConfigureAwait(false);
            throw new InvalidOperationException("The WireGuard tunnel program did not start.");
        }

        _process = process;
        HttpPort = bindPort;

        try
        {
            await WaitForListenerAsync(process, bindPort, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }

        StartWatchdog();
    }

    public async Task StopAsync()
    {
        Process? process;
        lock (_lifecycle)
        {
            process = _process;
            _process = null;
            HttpPort = 0;
        }

        CancelWatchdog();

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process had already left.
            }

            process.Dispose();
        }

        CloseJobHandle();

        var directory = _directory;
        _directory = null;
        if (directory is not null && Directory.Exists(directory))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // The next start uses a new directory.
            }
        }

        await Task.CompletedTask;
    }

    private void OnProcessExited(Process process)
    {
        CancelWatchdog();

        // StopAsync and the watchdog clear _process first, so a deliberate stop
        // must not look like a crash. Only the still-current process counts.
        bool unexpected;
        lock (_lifecycle)
        {
            unexpected = ReferenceEquals(_process, process);
        }

        if (unexpected)
        {
            ExitedUnexpectedly?.Invoke();
        }
    }

    private void StartWatchdog()
    {
        Process? process;
        lock (_lifecycle)
        {
            process = _process;
        }

        if (process is null)
        {
            return;
        }

        CancellationTokenSource watchdog;
        lock (_lifecycle)
        {
            _watchdogCts?.Cancel();
            _watchdogCts?.Dispose();
            watchdog = new CancellationTokenSource();
            _watchdogCts = watchdog;
        }

        AssignToKillOnCloseJob(process);

        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => OnProcessExited(process);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The process had already left.
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, watchdog.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelled by StopAsync/Dispose, the process exit handler,
                // or AppDomain.ProcessExit.
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            // Only the current generation owns teardown; a restart replaces
            // the CTS so a stale watchdog can never kill the new process.
            var isCurrent = false;
            lock (_lifecycle)
            {
                if (ReferenceEquals(_watchdogCts, watchdog))
                {
                    isCurrent = true;
                    _watchdogCts = null;
                }
            }

            if (!isCurrent)
            {
                watchdog.Dispose();
                return;
            }

            Process? owned;
            lock (_lifecycle)
            {
                owned = ReferenceEquals(_process, process) ? _process : null;
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                    HttpPort = 0;
                }
            }

            CloseJobHandle();
            watchdog.Dispose();

            if (owned is not null)
            {
                try
                {
                    if (!owned.HasExited)
                    {
                        owned.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The process had already left.
                }

                owned.Dispose();
            }
        });
    }

    private void CancelWatchdog()
    {
        try
        {
            lock (_lifecycle)
            {
                _watchdogCts?.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private void CloseJobHandle()
    {
        IntPtr handle;
        lock (_lifecycle)
        {
            handle = _jobHandle;
            _jobHandle = IntPtr.Zero;
        }

        if (handle != IntPtr.Zero)
        {
            // Closing the last job handle kills every assigned process when
            // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE is set.
            CloseHandle(handle);
        }
    }

    private void AssignToKillOnCloseJob(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        CloseJobHandle();

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return;
        }

        var limits = new ExtendedLimitInformation
        {
            BasicLimitInformation = new BasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>())
            || !AssignProcessToJobObject(job, process.Handle))
        {
            CloseHandle(job);
            return;
        }

        lock (_lifecycle)
        {
            _jobHandle = job;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref ExtendedLimitInformation info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public ulong MinWorkingSetSize;
        public ulong MaxWorkingSetSize;
        public uint ActiveProcessLimit;
        public ulong Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public ulong ProcessMemoryLimit;
        public ulong JobMemoryLimit;
        public ulong PeakProcessMemoryUsed;
        public ulong PeakJobMemoryUsed;
        public uint UiRestrictionsClass;
    }

    private static int ChooseAvailablePort(int preferredPort)
    {
        if (preferredPort is > 0 and <= 65535 && IsLoopbackPortFree(preferredPort))
        {
            return preferredPort;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool IsLoopbackPortFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task WaitForListenerAsync(Process process, int port, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + ReadyTimeout;
        while (true)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException("The WireGuard tunnel program stopped.");
            }

            if (await CanConnectLoopbackAsync(port, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new InvalidOperationException("The WireGuard tunnel program did not become ready.");
            }

            await Task.Delay(ReadyPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> CanConnectLoopbackAsync(int port, CancellationToken cancellationToken)
    {
        using var probe = new TcpClient();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(150));
            await probe.ConnectAsync(IPAddress.Loopback, port, timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static void EnsureExecutableOnUnix(string binary)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var mode = File.GetUnixFileMode(binary);
            if ((mode & UnixFileMode.UserExecute) == 0)
            {
                File.SetUnixFileMode(binary, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Read-only package locations already carry execute permissions.
        }
    }

    private string? ResolveBinary()
    {
        if (!string.IsNullOrWhiteSpace(_binaryOverride))
        {
            if (File.Exists(_binaryOverride))
            {
                return _binaryOverride;
            }

            // Explicit test overrides must not accidentally fall back to a host PATH install.
            if (!OperatingSystem.IsAndroid())
            {
                return null;
            }
        }

        var fromEnv = Environment.GetEnvironmentVariable("VARDY_WIREPROXY");
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
        {
            return fromEnv;
        }

        var name = OperatingSystem.IsWindows() ? "wireproxy.exe" : "wireproxy";
        var beside = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(beside))
        {
            return beside;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim(), name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

/// <summary>CONNECT to the local wireproxy HTTP listener.</summary>
public sealed class WireProxyDialer(int httpPort) : IVpnDialer
{
    public int HttpPort { get; } = httpPort;

    public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
        HttpConnectTunnel.DialAsync("127.0.0.1", HttpPort, host, port, null, cancellationToken);
}

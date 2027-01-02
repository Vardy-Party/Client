using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using VardyParty.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace VardyParty.Hosting;

public interface IVpnTunnelProgram : IDisposable
{
    int HttpPort { get; }

    /// <summary>Raised when the tunnel process exits while running (not via StopAsync).</summary>
    event Action? ExitedUnexpectedly;

    /// <summary>WireGuard handshake stages the tunnel program reports (initiated, complete).</summary>
    event Action<VpnPhase>? StageReached
    {
        add { }
        remove { }
    }

    Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken);

    Task StopAsync();

    /// <summary>
    /// The running tunnel's WireGuard stats (latest handshake, bytes sent and received), or
    /// null when the program does not expose them.
    /// </summary>
    Task<WireGuardTunnelStats?> ReadStatsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<WireGuardTunnelStats?>(null);
}

/// <summary>A tunnel program that gives a second try, after one that ran out, its own shorter wait.</summary>
internal interface IVpnTunnelRetry
{
    Task RetryStartAsync(string conf, int httpPort, CancellationToken cancellationToken);
}

/// <summary>
/// WireGuard's own counters for the tunnel's peer, from the device's IPC "get" output
/// (<c>last_handshake_time_sec</c>, <c>tx_bytes</c>, <c>rx_bytes</c>). Keys are never kept.
/// </summary>
public readonly record struct WireGuardTunnelStats(long LastHandshakeUnixSeconds, long TxBytes, long RxBytes)
{
    /// <summary>A handshake with the peer has completed.</summary>
    public bool HasHandshake => LastHandshakeUnixSeconds > 0;

    /// <summary>Reads the IPC "get" text; null when it names no peer.</summary>
    public static WireGuardTunnelStats? Parse(string? ipc)
    {
        if (string.IsNullOrWhiteSpace(ipc))
        {
            return null;
        }

        long handshake = 0, tx = 0, rx = 0;
        var sawPeer = false;
        foreach (var raw in ipc.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq];
            var value = line[(eq + 1)..];
            switch (key)
            {
                case "public_key":
                    sawPeer = true;
                    break;
                case "last_handshake_time_sec" when long.TryParse(value, out var h):
                    handshake = Math.Max(handshake, h);
                    break;
                case "tx_bytes" when long.TryParse(value, out var t):
                    tx += t;
                    break;
                case "rx_bytes" when long.TryParse(value, out var r):
                    rx += r;
                    break;
            }
        }

        return sawPeer ? new WireGuardTunnelStats(handshake, tx, rx) : null;
    }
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
/// <remarks>A program still running but not ready in time throws <see cref="TunnelNotReadyException"/>.</remarks>
public sealed class WireProxyHost : IVpnTunnelProgram, IVpnTunnelRetry
{
    /// <summary>
    /// How long a program that is still running gets to answer on its port. A start on a busy device
    /// can take well over 5s (Client#552); one that has exited is reported at once.
    /// </summary>
    internal static readonly TimeSpan DefaultReadyTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long the second try gets. With the first it must stay under
    /// <see cref="VpnCoordinator.StaleClaimGrace"/>: this device's claim is not ready while it starts,
    /// and another device may take an exit that stays so.
    /// </summary>
    internal static readonly TimeSpan DefaultRetryReadyTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(50);

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private const string WorkDirectoryPrefix = "vardy-vpn-";

    /// <summary>Starts the made-up request method the readiness check sends (Client#430).</summary>
    internal const string ReadyProbePrefix = "VARDYREADY";

    /// <summary>Shown when the operating system refuses to run the tunnel program.</summary>
    public const string CouldNotBeStarted = "The VPN program could not be started on this device.";

    private readonly string? _binaryOverride;
    private readonly string _workRoot;
    private readonly TimeSpan _readyTimeout;
    private readonly TimeSpan _retryReadyTimeout;
    private readonly ILogger _logger;
    private readonly EventHandler _processExitHandler;
    private readonly object _lifecycle = new();
    private Process? _process;
    /// <summary>Sanitized stderr of <see cref="_process"/>, for the exit log line.</summary>
    private StringBuilder? _stderr;
    private string? _directory;
    private CancellationTokenSource? _watchdogCts;
    private IntPtr _jobHandle;
    private int _stopped;

    /// <param name="binaryOverride">Explicit path to the tunnel program (for example the Android native library).</param>
    /// <param name="logger">Receives Job Object failures. The profile is never logged.</param>
    /// <param name="workRoot">
    /// Folder that holds the per-run directory with the private-key config.
    /// Defaults to the shared temp root; a head can pass an app-private folder.
    /// </param>
    public WireProxyHost(string? binaryOverride = null, ILogger<WireProxyHost>? logger = null, string? workRoot = null)
        : this(DefaultReadyTimeout, binaryOverride, logger, workRoot)
    {
    }

    /// <summary>Test seam: a shorter wait for a program that is meant never to answer.</summary>
    internal WireProxyHost(
        TimeSpan readyTimeout,
        string? binaryOverride = null,
        ILogger<WireProxyHost>? logger = null,
        string? workRoot = null,
        TimeSpan? retryReadyTimeout = null)
    {
        _readyTimeout = readyTimeout;
        _retryReadyTimeout = retryReadyTimeout ?? DefaultRetryReadyTimeout;
        _binaryOverride = binaryOverride;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _workRoot = string.IsNullOrWhiteSpace(workRoot) ? Path.GetTempPath() : workRoot;
        // Graceful-exit teardown only (not a hard-kill guarantee; the Windows
        // Job Object is that): if the host process exits normally, wake the
        // watchdog so the child is stopped even when Dispose is never reached.
        _processExitHandler = (_, _) => CancelWatchdog();
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
    }

    public int HttpPort { get; private set; }

    public event Action? ExitedUnexpectedly;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;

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

    // Not silent: wireguard-go's log lines are the only signal for the handshake stages
    // (see ReadStage). They go to stdout, are parsed, and are never logged.
    internal static string[] BuildArguments(string configPath, int infoPort = 0) =>
        infoPort > 0
            ? ["-c", configPath, "-i", "127.0.0.1:" + infoPort.ToString(System.Globalization.CultureInfo.InvariantCulture)]
            : ["-c", configPath];

    /// <summary>Loopback port of the tunnel program's health endpoint (<c>/metrics</c>); 0 when none.</summary>
    public int InfoPort { get; private set; }

    /// <inheritdoc />
    public async Task<WireGuardTunnelStats?> ReadStatsAsync(CancellationToken cancellationToken)
    {
        var port = InfoPort;
        if (port <= 0)
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            return WireGuardTunnelStats.Parse(await ReadMetricsAsync(port, timeout.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                       && !cancellationToken.IsCancellationRequested)
        {
            // Not listening yet: the next poll tries again.
            return new WireGuardTunnelStats(0, 0, 0);
        }
    }

    /// <summary>
    /// Plain HTTP/1.0 GET of <c>/metrics</c> over a loopback socket (no platform HTTP stack,
    /// so Android's cleartext policy does not apply). Keys arrive redacted.
    /// </summary>
    internal static async Task<string> ReadMetricsAsync(int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
        await using var stream = client.GetStream();
        await stream.WriteAsync("GET /metrics HTTP/1.0\r\nHost: 127.0.0.1\r\n\r\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var response = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        var body = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return body >= 0 ? response[(body + 4)..] : "";
    }

    /// <summary>The WireGuard stage a wireguard-go log line reports, if any.</summary>
    internal static VpnPhase? ReadStage(string? line) =>
        line is null ? null
        : line.Contains("Sending handshake initiation", StringComparison.Ordinal) ? VpnPhase.HandshakeInitiated
        : line.Contains("Received handshake response", StringComparison.Ordinal) ? VpnPhase.HandshakeComplete
        : null;

    public event Action<VpnPhase>? StageReached;

    private void OnTunnelOutput(string? line)
    {
        if (ReadStage(line) is { } stage)
        {
            try
            {
                StageReached?.Invoke(stage);
            }
            catch
            {
                // Subscribers must not break the tunnel's output pump.
            }
        }
    }

    /// <summary>
    /// Whether the program is run from a copy beside its config. Android 10 and later refuses to
    /// run a file the app wrote into its own storage (Client#381), so there it runs from the native
    /// library folder where the installer put it. Android 9 and earlier (the TV) keeps the copy it
    /// has always run. Other platforms run the resolved path.
    /// </summary>
    internal static bool StagesLaunchCopy(bool isAndroid, bool isAndroid10OrLater) =>
        isAndroid && !isAndroid10OrLater;

    /// <summary>Returns the file to run: the source itself, or a copy of it in the work directory.</summary>
    internal static string PrepareLaunchBinary(string sourceBinary, string workDirectory, bool stageBesideConfig)
    {
        if (!stageBesideConfig)
        {
            return sourceBinary;
        }

        Directory.CreateDirectory(workDirectory);
        var staged = Path.Combine(workDirectory, "wireproxy");
        File.Copy(sourceBinary, staged, overwrite: true);
        EnsureExecutableOnUnix(staged);
        return staged;
    }

    public Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken) =>
        StartAsync(conf, httpPort, _readyTimeout, cancellationToken);

    /// <inheritdoc />
    public Task RetryStartAsync(string conf, int httpPort, CancellationToken cancellationToken) =>
        StartAsync(conf, httpPort, _retryReadyTimeout, cancellationToken);

    private async Task StartAsync(string conf, int httpPort, TimeSpan readyTimeout, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _stopped, 0);
        await StopAsync().ConfigureAwait(false);
        var binary = ResolveBinary();
        if (binary is null)
        {
            throw new InvalidOperationException("The WireGuard tunnel program was not found.");
        }

        var bindPort = ChooseAvailablePort(httpPort);
        var infoPort = ChooseAvailablePort(0);
        var config = WireProxyConfig.Build(conf, bindPort);
        SweepStaleWorkDirectories(
            _workRoot,
            Environment.ProcessId,
            CurrentProcessStartUtc(),
            IsProcessAlive,
            _logger);
        _directory = Path.Combine(
            _workRoot,
            WorkDirectoryPrefix + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        binary = PrepareLaunchBinary(
            binary,
            _directory,
            StagesLaunchCopy(OperatingSystem.IsAndroid(), OperatingSystem.IsAndroidVersionAtLeast(29)));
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

        var stderr = new StringBuilder(capacity: 512);
        var startLog = new TunnelStartLog();
        var probe = new ReadyProbe(ReadyProbePrefix + Guid.NewGuid().ToString("N"));
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = binary,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            }
        };
        foreach (var arg in BuildArguments(configPath, infoPort))
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data) || probe.Observe(e.Data))
            {
                return;
            }

            OnTunnelOutput(e.Data);
            startLog.Add(e.Data);
            if (ReadStage(e.Data) is not null
                || e.Data.StartsWith("DEBUG:", StringComparison.Ordinal)
                || e.Data.Contains("Health metric request", StringComparison.Ordinal))
            {
                return;
            }

            lock (stderr)
            {
                if (stderr.Length >= 2_000)
                {
                    return;
                }

                stderr.AppendLine(SanitizeTunnelOutput(e.Data));
            }
        };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null && probe.Observe(e.Data))
            {
                return;
            }

            OnTunnelOutput(e.Data);
            startLog.Add(e.Data);
        };

        bool launched;
        try
        {
            launched = process.Start();
        }
        catch (Win32Exception ex)
        {
            // Refused by the operating system. The VPN paths handle InvalidOperationException, so the
            // screen leaves "connecting" and says why; the cause stays attached for the log.
            process.Dispose();
            await StopAsync().ConfigureAwait(false);
            throw new InvalidOperationException(CouldNotBeStarted, ex);
        }

        if (!launched)
        {
            await StopAsync().ConfigureAwait(false);
            throw new InvalidOperationException("The WireGuard tunnel program did not start.");
        }

        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        lock (_lifecycle)
        {
            _process = process;
            _stderr = stderr;
        }

        HttpPort = bindPort;
        InfoPort = infoPort;

        var started = Stopwatch.StartNew();
        try
        {
            await WaitForListenerAsync(process, bindPort, readyTimeout, probe, () =>
            {
                lock (stderr)
                {
                    return stderr.ToString();
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                await LogFailedStartAsync(process, bindPort, started.Elapsed, startLog).ConfigureAwait(false);
            }

            await StopAsync().ConfigureAwait(false);
            throw;
        }

        StartWatchdog();
    }

    /// <summary>Client#364: whether the program left or hung, and what it printed, before it is stopped.</summary>
    private async Task LogFailedStartAsync(Process process, int port, TimeSpan waited, TunnelStartLog startLog)
    {
        string state;
        try
        {
            if (process.HasExited)
            {
                // Gives the output readers a moment to finish before the lines are read.
                using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await process.WaitForExitAsync(drain.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // A grandchild still holds the pipe: log what has arrived.
                }
                state = DescribeExitCode(process.ExitCode, null, OperatingSystem.IsLinux() || OperatingSystem.IsAndroid());
            }
            else
            {
                state = "still running";
            }
        }
        catch (InvalidOperationException)
        {
            // Another caller stopped and disposed it while this start was waiting.
            state = "stopped by another caller";
        }

        _logger.LogWarning(
            "WireGuard tunnel program failed to start: {State} after {Seconds:0.0}s waiting for loopback port {Port}. Last output: {Output}",
            state,
            waited.TotalSeconds,
            port,
            startLog.ToString());
    }

    public async Task StopAsync()
    {
        Process? process;
        lock (_lifecycle)
        {
            process = _process;
            _process = null;
            _stderr = null;
            HttpPort = 0;
            InfoPort = 0;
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

    internal void OnProcessExited(Process process)
    {
        // StopAsync and the watchdog clear _process first, so a deliberate stop
        // must not look like a crash. Only the still-current process counts.
        bool unexpected;
        StringBuilder? stderr;
        CancellationTokenSource? watchdog;
        lock (_lifecycle)
        {
            unexpected = ReferenceEquals(_process, process);
            stderr = unexpected ? _stderr : null;
            // This run's watchdog only: a late exit from a stopped run must not cancel the next run's.
            watchdog = unexpected ? _watchdogCts : null;
        }

        // After the check above: the cancelled watchdog clears _process.
        try
        {
            watchdog?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        if (unexpected)
        {
            // Name the exit code / signal (e.g. Android seccomp SIGSYS from a
            // Linux wireproxy build) so a TV tunnel death is diagnosable from
            // logcat instead of only showing up as "VPN reconnecting".
            string? stderrText = null;
            if (stderr is not null)
            {
                lock (stderr)
                {
                    stderrText = stderr.ToString();
                }
            }

            _logger.LogWarning(
                "WireGuard tunnel program exited unexpectedly: {Detail}",
                FormatExitDetail(process, stderrText));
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
            // Subscribed first: a program that has already exited raises Exited from the line that enables it.
            process.Exited += (_, _) => OnProcessExited(process);
            process.EnableRaisingEvents = true;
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

        var job = CreateKillOnCloseJob(process, _logger);
        if (job == IntPtr.Zero)
        {
            return;
        }

        lock (_lifecycle)
        {
            _jobHandle = job;
        }
    }

    /// <summary>
    /// Creates a Windows Job Object with kill-on-close and assigns the process
    /// to it. Returns the job handle (closing it kills the process tree), or
    /// <see cref="IntPtr.Zero"/> after logging the Win32 error. Never throws.
    /// </summary>
    internal static IntPtr CreateKillOnCloseJob(Process process, ILogger logger)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            logger.LogWarning("Could not create the tunnel Job Object (Win32 error {Error})", Marshal.GetLastWin32Error());
            return IntPtr.Zero;
        }

        var limits = new ExtendedLimitInformation
        {
            BasicLimitInformation = new BasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            logger.LogWarning("Could not configure the tunnel Job Object (Win32 error {Error})", Marshal.GetLastWin32Error());
            CloseHandle(job);
            return IntPtr.Zero;
        }

        if (!AssignProcessToJobObject(job, process.Handle))
        {
            logger.LogWarning("Could not assign the tunnel process to its Job Object (Win32 error {Error})", Marshal.GetLastWin32Error());
            CloseHandle(job);
            return IntPtr.Zero;
        }

        return job;
    }

    /// <summary>Closes a handle returned by <see cref="CreateKillOnCloseJob"/>.</summary>
    internal static void CloseJob(IntPtr job)
    {
        if (job != IntPtr.Zero)
        {
            CloseHandle(job);
        }
    }

    /// <summary>
    /// Removes <c>vardy-vpn-*</c> directories left by a process that was
    /// killed before it could delete its private-key config. A directory named
    /// for a process id is stale when that process is gone; a legacy
    /// directory without an id is stale when it predates this process.
    /// Never touches this process's own directories. Never throws.
    /// </summary>
    internal static void SweepStaleWorkDirectories(
        string root,
        int currentProcessId,
        DateTime currentProcessStartUtc,
        Func<int, bool> isProcessAlive,
        ILogger logger)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(root, WorkDirectoryPrefix + "*"))
            {
                try
                {
                    var suffix = Path.GetFileName(directory)[WorkDirectoryPrefix.Length..];
                    var dash = suffix.IndexOf('-', StringComparison.Ordinal);
                    bool stale;
                    if (dash > 0 && int.TryParse(suffix.AsSpan(0, dash), out var ownerId))
                    {
                        stale = ownerId != currentProcessId && !isProcessAlive(ownerId);
                    }
                    else
                    {
                        stale = Directory.GetLastWriteTimeUtc(directory) < currentProcessStartUtc;
                    }

                    if (stale)
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not remove a stale tunnel work directory");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not scan for stale tunnel work directories");
        }
    }

    private static DateTime CurrentProcessStartUtc()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            return current.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Without a start time no legacy directory counts as stale.
            return DateTime.MinValue;
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Cannot tell; keep the directory.
            return true;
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
        public nuint MinWorkingSetSize;
        public nuint MaxWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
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

    /// <summary>
    /// Client#430: ready means the started program answered on <paramref name="port"/>. Another program can
    /// hold the port, so an answer alone proves nothing: each try sends a request with a method made up for
    /// this start, and only the program that reads it names that method in the output this host reads.
    /// </summary>
    private static async Task WaitForListenerAsync(
        Process process,
        int port,
        TimeSpan readyTimeout,
        ReadyProbe probe,
        Func<string> stderrSnapshot,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + readyTimeout;
        while (true)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException(StoppedMessage(process, stderrSnapshot()));
            }

            if (probe.Seen)
            {
                return;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TunnelNotReadyException();
            }

            await SendReadyProbeAsync(port, probe.Method, cancellationToken).ConfigureAwait(false);
            await Task.Delay(ReadyPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static string StoppedMessage(Process process, string? stderr)
    {
        var detail = FormatExitDetail(process, stderr);
        return string.IsNullOrWhiteSpace(detail)
            ? "The WireGuard tunnel program stopped."
            : "The WireGuard tunnel program stopped. " + detail;
    }

    internal static string FormatExitDetail(Process process, string? stderr)
    {
        string? code = null;
        try
        {
            code = DescribeExitCode(
                process.ExitCode,
                stderr,
                // Signal numbers below are Linux/Android numbering.
                OperatingSystem.IsLinux() || OperatingSystem.IsAndroid());
        }
        catch (InvalidOperationException)
        {
            // The process handle is already gone.
        }

        var text = SanitizeTunnelOutput(stderr)?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return code ?? "";
        }

        if (text.Length > 240)
        {
            text = text[..240].TrimEnd() + "…";
        }

        return string.IsNullOrWhiteSpace(code) ? text : code + ": " + text;
    }

    /// <summary>
    /// "exit N", plus the signal when the code is .NET's 128+signo encoding of
    /// a signal death on Unix, or a SIGSYS hint when Go reports a blocked
    /// syscall on stderr (Go exits 2 after "SIGSYS: bad system call" — the
    /// Android seccomp kill of a Linux Landlock wireproxy build).
    /// </summary>
    internal static string DescribeExitCode(int exitCode, string? stderr, bool linuxSignals)
    {
        var text = "exit " + exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (linuxSignals && exitCode is > 128 and < 128 + 65)
        {
            var signal = exitCode - 128;
            var name = SignalName(signal);
            return text + " (signal " + signal.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + (name is null ? "" : " " + name) + ")";
        }

        if (!string.IsNullOrEmpty(stderr) && stderr.Contains("SIGSYS", StringComparison.Ordinal))
        {
            return text + " (SIGSYS: syscall blocked by seccomp)";
        }

        return text;
    }

    private static string? SignalName(int signal) => signal switch
    {
        1 => "SIGHUP",
        2 => "SIGINT",
        3 => "SIGQUIT",
        4 => "SIGILL",
        6 => "SIGABRT",
        7 => "SIGBUS",
        9 => "SIGKILL",
        11 => "SIGSEGV",
        13 => "SIGPIPE",
        15 => "SIGTERM",
        31 => "SIGSYS",
        _ => null
    };

    /// <summary>
    /// Drop anything that looks like a WireGuard private key so stderr never
    /// reaches the status line or logs with secrets.
    /// </summary>
    internal static string? SanitizeTunnelOutput(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains("PrivateKey", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = "PrivateKey = [redacted]";
            }

            lines[i] = TunnelStartLog.RedactRejectedKey(lines[i]);
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Sends <paramref name="method"/> to whatever listens on the loopback port. The tunnel program refuses an
    /// unknown method without dialling anywhere. The request names no destination and carries nothing private.
    /// </summary>
    private static async Task SendReadyProbeAsync(int port, string method, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(150));
            await client.ConnectAsync(IPAddress.Loopback, port, timeoutCts.Token).ConfigureAwait(false);
            await using var stream = client.GetStream();
            var request = Encoding.ASCII.GetBytes(method + " / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
            await stream.WriteAsync(request, timeoutCts.Token).ConfigureAwait(false);
            // Waits for the refusal so the request is read before the socket closes.
            await stream.ReadAsync(new byte[64], timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Nothing answered in time; the next try asks again.
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            // Nothing listens yet, or it hung up.
        }
    }

    /// <summary>Whether the program's own output has refused this start's probe method.</summary>
    internal sealed class ReadyProbe(string method)
    {
        private volatile bool _seen;

        public string Method { get; } = method;

        public bool Seen => _seen;

        /// <summary>
        /// True when the line is the program refusing this probe, so it is kept out of status text and logs.
        /// A <c>-i</c> info port request prints its path, which whoever asks chooses, so those lines never count.
        /// </summary>
        public bool Observe(string line)
        {
            if (line.Contains("Health metric request", StringComparison.Ordinal)
                || !line.Contains("unsupported protocol: " + Method, StringComparison.Ordinal))
            {
                return false;
            }

            _seen = true;
            return true;
        }
    }

    private static void EnsureExecutableOnUnix(string binary)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsAndroid())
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

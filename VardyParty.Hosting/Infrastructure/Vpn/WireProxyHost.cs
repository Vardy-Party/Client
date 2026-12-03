using System.Diagnostics;
using System.Text;

namespace VardyParty.Hosting;

public interface IVpnTunnelProgram
{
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
            throw new InvalidOperationException("Mullvad profile is not a WireGuard configuration.");
        }

        var body = conf.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        if (body.Contains("[http]", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Mullvad profile already contains a proxy section.");
        }

        return body + "\n\n[http]\nBindAddress = 127.0.0.1:" + httpPort + "\n";
    }
}

/// <summary>
/// Starts wireproxy for this exit device. The binary is <c>VARDY_WIREPROXY</c>,
/// beside the app, or on PATH. It is not downloaded.
/// </summary>
public sealed class WireProxyHost : IVpnTunnelProgram
{
    private readonly string? _binaryOverride;
    private Process? _process;
    private string? _directory;

    public WireProxyHost(string? binaryOverride = null)
    {
        _binaryOverride = binaryOverride;
    }

    public int HttpPort { get; private set; }

    public async Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken)
    {
        await StopAsync().ConfigureAwait(false);
        var binary = ResolveBinary();
        if (binary is null)
        {
            throw new InvalidOperationException("The Mullvad tunnel program was not found.");
        }

        var config = WireProxyConfig.Build(conf, httpPort);
        _directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var configPath = Path.Combine(_directory, "wireproxy.conf");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using (var stream = new FileStream(configPath, options))
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(config), cancellationToken).ConfigureAwait(false);
        }

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = binary,
                ArgumentList = { configPath },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = false,
                RedirectStandardOutput = false
            }
        };
        if (!process.Start())
        {
            throw new InvalidOperationException("The Mullvad tunnel program did not start.");
        }

        _process = process;
        HttpPort = httpPort;
        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        if (process.HasExited)
        {
            throw new InvalidOperationException("The Mullvad tunnel program stopped.");
        }
    }

    public async Task StopAsync()
    {
        var process = _process;
        _process = null;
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

    private string? ResolveBinary()
    {
        if (!string.IsNullOrWhiteSpace(_binaryOverride))
        {
            return File.Exists(_binaryOverride) ? _binaryOverride : null;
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
    public async Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken)
    {
        var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, httpPort, cancellationToken).ConfigureAwait(false);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes(
            "CONNECT " + host + ":" + port + " HTTP/1.1\r\nHost: " + host + ":" + port + "\r\n\r\n");
        await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        var header = new byte[256];
        var read = await stream.ReadAsync(header, cancellationToken).ConfigureAwait(false);
        var text = Encoding.ASCII.GetString(header, 0, read);
        if (!text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && !text.StartsWith("HTTP/1.0 200", StringComparison.Ordinal))
        {
            client.Dispose();
            throw new IOException("Mullvad tunnel rejected the connection.");
        }

        return new VpnOwnedStream(stream, client);
    }

    private sealed class VpnOwnedStream(Stream inner, System.Net.Sockets.TcpClient client) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                client.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

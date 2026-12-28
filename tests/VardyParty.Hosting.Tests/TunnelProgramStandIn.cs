using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// A script standing in for the tunnel program. The script is the process and its output; the socket is held by
/// the test (<see cref="ListenOnTheConfiguredPortAsync"/>). A listener that is the program's socket has the
/// script report the request it was sent, as the real program does. A foreign listener cannot.
/// </summary>
internal sealed class TunnelProgramStandIn
{
    private readonly string _root;
    private readonly string _say;

    public TunnelProgramStandIn(string root)
    {
        _root = root;
        _say = System.IO.Path.Combine(root, "say");
        ExitFlag = System.IO.Path.Combine(root, "exit");

        if (OperatingSystem.IsWindows())
        {
            Path = System.IO.Path.Combine(root, "tunnel.cmd");
            File.WriteAllText(Path,
                $"@echo off\r\n:wait\r\nif exist \"{ExitFlag}\" exit 3\r\n"
                + $"if exist \"{_say}\" (type \"{_say}\" 1>&2 & del \"{_say}\")\r\nping -n 2 127.0.0.1 >nul\r\ngoto wait\r\n");
            return;
        }

        Path = System.IO.Path.Combine(root, "tunnel.sh");
        File.WriteAllText(Path,
            $"#!/bin/sh\nwhile [ ! -f '{ExitFlag}' ]; do if [ -f '{_say}' ]; then cat '{_say}' >&2; rm -f '{_say}'; fi; sleep 0.1; done\nexit 3\n");
        File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public string Path { get; }

    public string ExitFlag { get; }

    /// <summary>The line the real program writes when it refuses a request method.</summary>
    public const string Refusal = "unsupported protocol: ";

    /// <summary>
    /// Waits for the config of a start in progress and listens on the port it names. <paramref name="says"/> is
    /// written before the request's method in the line the program reports.
    /// </summary>
    public async Task<Listener> ListenOnTheConfiguredPortAsync(bool asTheProgram, string says = Refusal)
    {
        for (var i = 0; i < 500; i++)
        {
            var config = Directory.GetFiles(_root, "wireproxy.conf", SearchOption.AllDirectories).FirstOrDefault();
            if (config is not null && BindPort(config) is { } port)
            {
                return new Listener(port, asTheProgram ? _say : null, says);
            }

            await Task.Delay(10);
        }

        throw new InvalidOperationException("No tunnel config was written.");
    }

    private static int? BindPort(string config)
    {
        try
        {
            var match = Regex.Match(File.ReadAllText(config), @"BindAddress\s*=\s*127\.0\.0\.1:(\d+)");
            return match.Success ? int.Parse(match.Groups[1].Value) : null;
        }
        catch (IOException)
        {
            return null; // still being written
        }
    }

    internal sealed class Listener : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly string? _say;
        private readonly string _says;
        private readonly List<string> _requests = [];

        public Listener(int port, string? say, string says = Refusal)
        {
            _say = say;
            _says = says;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (_requests)
                {
                    return _requests.ToList();
                }
            }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    try
                    {
                        await ServeOneAsync();
                    }
                    catch (Exception ex) when (ex is IOException or SocketException && !_stop.IsCancellationRequested)
                    {
                        // The host gave up on that one connection; the next is served.
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException
                                           or ObjectDisposedException or InvalidOperationException)
            {
                // The test has finished with it.
            }
        }

        private async Task ServeOneAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            await using var stream = client.GetStream();
            var buffer = new byte[1024];
            var read = await stream.ReadAsync(buffer, _stop.Token);
            var request = Encoding.ASCII.GetString(buffer, 0, read);
            lock (_requests)
            {
                _requests.Add(request);
            }

            if (_say is not null)
            {
                Say(_says + request.Split(' ')[0]);
            }

            // A foreign listener sends the request straight back: an answer that names it proves nothing.
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 405 Method Not Allowed\r\n\r\n" + request), _stop.Token);
        }

        private void Say(string line)
        {
            try
            {
                File.WriteAllText(_say! + ".tmp", line + Environment.NewLine);
                File.Move(_say + ".tmp", _say!, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The script holds the last line; the next request says it again.
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}

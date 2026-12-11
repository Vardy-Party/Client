using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

/// <summary>
/// Mock address echo: answers any HTTP request with a fixed JSON identity (documentation
/// addresses only). One stands for "the internet as seen from the Exit", one for "as seen
/// from the Server host directly".
/// </summary>
public sealed class IpEcho : IDisposable
{
    public const string ExitIp = "198.51.100.10";
    public const string HostIp = "203.0.113.10";

    private readonly TcpListener _listener;
    private readonly string _body;
    private int _requests;

    public IpEcho(string ip, string country, string asn)
    {
        _body = $$"""{"ip":"{{ip}}","country":"{{country}}","asn":"{{asn}}","asn_org":"Placeholder Network {{asn}}","city":"Placeholder City"}""";
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Requests => Volatile.Read(ref _requests);

    private async Task LoopAsync()
    {
        while (true)
        {
            TcpClient c;
            try
            {
                c = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (c)
                {
                    try
                    {
                        var s = c.GetStream();
                        var buf = new byte[8192];
                        var head = new StringBuilder();
                        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                        {
                            var n = await s.ReadAsync(buf);
                            if (n == 0)
                            {
                                return;
                            }

                            head.Append(Encoding.ASCII.GetString(buf, 0, n));
                        }

                        Interlocked.Increment(ref _requests);
                        var body = Encoding.UTF8.GetBytes(_body);
                        var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        await s.WriteAsync(Encoding.ASCII.GetBytes(resp));
                        await s.WriteAsync(body);
                    }
                    catch (Exception)
                    {
                    }
                }
            });
        }
    }

    public void Dispose() => _listener.Stop();
}

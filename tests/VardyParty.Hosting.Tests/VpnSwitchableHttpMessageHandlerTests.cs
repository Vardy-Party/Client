using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class VpnSwitchableHttpMessageHandlerTests
{
    [Fact]
    public async Task SendAsync_WhenTheTransportChangesMidResponse_TheBodyStillCompletes()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var request = new byte[1024];
            _ = await stream.ReadAsync(request);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\nhello"));
            await stream.FlushAsync();
            await releaseTail.Task;
            await stream.WriteAsync(Encoding.ASCII.GetBytes("world"));
            await stream.FlushAsync();
        });
        var created = new List<SocketsHttpHandler>();
        var transport = new VpnClientTransport();
        using var sut = new VpnSwitchableHttpMessageHandler(
            () =>
            {
                var inner = new SocketsHttpHandler();
                lock (created)
                {
                    created.Add(inner);
                }

                return inner;
            },
            transport);
        using var http = new HttpClient(sut);

        // Act
        using var response = await http.GetAsync(
            new Uri($"http://127.0.0.1:{port}/segment"),
            HttpCompletionOption.ResponseHeadersRead);
        transport.Use(FailClosedDialer.Instance);
        releaseTail.SetResult();
        var body = await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await server;

        // Assert — the handler rotated, and the in-flight body was not cut short.
        Assert.Equal("helloworld", body);
        Assert.Equal(2, created.Count);
        Assert.NotSame(created[0], sut.CurrentInner);
    }

    [Fact]
    public async Task SendAsync_AfterTheTransportChanges_TheRetiredHandlerIsDisposedOnceIdle()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var request = new byte[1024];
            _ = await stream.ReadAsync(request);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
            await stream.FlushAsync();
        });
        var created = new List<SocketsHttpHandler>();
        var transport = new VpnClientTransport();
        using var sut = new VpnSwitchableHttpMessageHandler(
            () =>
            {
                var inner = new SocketsHttpHandler();
                lock (created)
                {
                    created.Add(inner);
                }

                return inner;
            },
            transport);
        using var http = new HttpClient(sut);
        var text = await http.GetStringAsync(new Uri($"http://127.0.0.1:{port}/ping"));
        await server;

        // Act
        transport.Use(FailClosedDialer.Instance);
        using var probe = new HttpMessageInvoker(created[0], disposeHandler: false);
        var retired = await Record.ExceptionAsync(() => probe.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:1/"),
            CancellationToken.None));

        // Assert
        Assert.Equal("ok", text);
        Assert.IsType<ObjectDisposedException>(retired);
    }
}

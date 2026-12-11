using System.Text;
using VardyParty.Protocol.Conformance.Tests.Harness;

namespace VardyParty.Protocol.Conformance.Tests.HarnessChecks;

/// <summary>The recording proxy must see every request head and nothing else.</summary>
[Trait("Category", "Conformance")]
[Trait("Layer", "harness")]
public sealed class RecorderFramingTests
{
    private static List<RecordedRequest> Parse(params string[] pieces)
    {
        var seen = new List<RecordedRequest>();
        var parser = new TlsMitmProxy.RequestStreamParser(seen.Add);
        foreach (var piece in pieces)
        {
            parser.Feed(Encoding.ASCII.GetBytes(piece));
        }

        return seen;
    }

    [Fact]
    public void KeepAliveRequests_WithFixedAndChunkedBodies_AreEachRecordedOnce()
    {
        // Arrange
        var stream =
            "POST /vpn/enable HTTP/1.1\r\nHost: h\r\nContent-Length: 5\r\nX-Vardy-Connection: c\r\n\r\nhello"
            + "POST /vpn/stage HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\nX-Vardy-Connection: c\r\n\r\nA9\r\n" + new string('x', 0xA9) + "\r\nE\r\n" + new string('y', 14) + "\r\n0\r\n\r\n"
            + "GET /vpn HTTP/1.1\r\nHost: h\r\nX-Vardy-Connection: c\r\n\r\n";

        var bytes = Encoding.ASCII.GetBytes(stream);
        var seen = new List<RecordedRequest>();
        var parser = new TlsMitmProxy.RequestStreamParser(seen.Add);

        // Act
        foreach (var b in bytes)
        {
            parser.Feed([b]); // worst case: one byte per read
        }

        // Assert
        Assert.Equal(["/vpn/enable", "/vpn/stage", "/vpn"], seen.Select(r => r.Path));
        Assert.All(seen, r => Assert.Equal("c", r.Header("X-Vardy-Connection")));
    }

    [Fact]
    public void AfterAnUpgrade_TheRestIsOpaque()
    {
        // Arrange
        // Act
        var seen = Parse(
            "GET /vpn/tunnel HTTP/1.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n",
            "GET /looks-like-a-request HTTP/1.1\r\n\r\n");

        // Assert
        Assert.Equal("/vpn/tunnel", Assert.Single(seen).Path);
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using DeadCellsMultiplayerMod.Network;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class TcpTransportTests
{
    private static List<string> Feed(TcpLineReader reader, ReadOnlySpan<byte> data)
    {
        int offset = 0;
        var result = new List<string>();
        while (reader.TryRead(data, ref offset, out var line)) result.Add(line);
        Assert.Equal(data.Length, offset);
        return result;
    }

    [Fact]
    public void LineLimitIsIndependentOfTcpReadBoundaries()
    {
        const int limit = 4096;
        string large = new('a', limit - 1);
        byte[] wire = Encoding.UTF8.GetBytes(large + "\nUSER|2|Иван🦊\nPING\n");
        for (int split = limit - 3; split <= wire.Length; split++)
        {
            var reader = new TcpLineReader(limit);
            var result = Feed(reader, wire.AsSpan(0, split));
            result.AddRange(Feed(reader, wire.AsSpan(split)));
            Assert.Equal(new[] { large, "USER|2|Иван🦊", "PING" }, result);
        }
    }

    [Fact]
    public void OversizedLineStillFailsEvenWhenSplit()
    {
        var reader = new TcpLineReader(10);
        Assert.Empty(Feed(reader, "12345"u8));
        Assert.Throws<InvalidDataException>(() => Feed(reader, "67890\n"u8));
        Assert.Throws<InvalidDataException>(() => Feed(new TcpLineReader(10), "12345678901"u8));
    }

    [Fact]
    public void TrafficCountsSocketReadsIncludingNonMobLinesAndDoesNotLeakBetweenSessions()
    {
        var disconnected = new NetTrafficDiagnostics();
        disconnected.RecordSendError();
        var current = new NetTrafficDiagnostics();
        var bytes = "PING\nUSER|2|Иван\n"u8;
        current.RecordTcpRead(bytes[..13]);
        current.RecordTcpRead(bytes[13..]);
        var sample = current.TakeSample();
        Assert.Equal(2, sample.ReceivedLines);
        Assert.Equal(bytes.Length, sample.ReceivedBytes);
        Assert.Equal(0, sample.SendErrors);
        Assert.Equal(1, disconnected.TakeSample().SendErrors);
        Assert.Equal(0, current.TakeSample().ReceivedBytes);
    }

    [Fact]
    public async Task RetryPolicyIsPerConnectedSocketAndSkipsLocalCoop()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
        using var host = await listener.AcceptTcpClientAsync(timeout.Token);
        const SocketOptionLevel tcp = SocketOptionLevel.Tcp;
        const SocketOptionName option = NetNode.WindowsTcpMaxRt;
        static int Read(Socket socket) => (int)socket.GetSocketOption(tcp, option)!;
        // Exercise the non-loopback policy on real sockets without sending
        // anything outside this process.
        var remote = IPAddress.Parse("192.0.2.10");
        int before = Read(host.Client);
        Assert.False(NetNode.ConfigureTcpRetry(client.Client, IPAddress.Loopback));
        Assert.Equal(0, Read(client.Client));
        Assert.True(NetNode.ConfigureTcpRetry(client.Client, remote));
        Assert.Equal(NetNode.TcpRetrySeconds, Read(client.Client));
        Assert.Equal(before, Read(host.Client));
        host.Client.SetSocketOption(tcp, option, 90);
        Assert.False(NetNode.ConfigureTcpRetry(host.Client, remote));
        Assert.Equal(90, Read(host.Client));
        await client.GetStream().WriteAsync("PING\n"u8.ToArray(), timeout.Token);
        var data = new byte[5];
        await host.GetStream().ReadExactlyAsync(data, timeout.Token);
        Assert.Equal("PING", Assert.Single(Feed(new TcpLineReader(5), data)));
    }
}

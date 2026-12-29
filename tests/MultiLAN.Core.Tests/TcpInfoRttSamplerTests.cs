using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// TCP_INFO decoding (VELO-102): only a real measurement becomes a value; everything else is
/// null. Raw buffers and failures come from a fake native API, so this runs on any OS.
/// </summary>
public class TcpInfoRttSamplerTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class FakeNativeApi : ITcpInfoNativeApi
    {
        public bool IsSupported { get; init; } = true;
        public uint State { get; init; } = TcpInfoV0.StateEstablished;
        public uint RttUs { get; init; } = 1500;
        public uint MinRttUs { get; init; } = 1000;
        public uint BytesRetrans { get; init; }
        public int BytesReturned { get; init; } = TcpInfoV0.TcpInfoV0Size;
        public Exception? Failure { get; init; }
        public int Queries { get; private set; }

        public int Query(Socket socket, byte[] tcpInfoV0)
        {
            Queries++;
            if (Failure is not null) throw Failure;
            BinaryPrimitives.WriteUInt32LittleEndian(tcpInfoV0.AsSpan(TcpInfoV0.StateOffset), State);
            BinaryPrimitives.WriteUInt32LittleEndian(tcpInfoV0.AsSpan(TcpInfoV0.RttUsOffset), RttUs);
            BinaryPrimitives.WriteUInt32LittleEndian(tcpInfoV0.AsSpan(TcpInfoV0.MinRttUsOffset), MinRttUs);
            BinaryPrimitives.WriteUInt32LittleEndian(tcpInfoV0.AsSpan(68), BytesRetrans);
            return BytesReturned;
        }
    }

    private static TimeSpan? Sample(ITcpInfoNativeApi native)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        return new TcpInfoRttSampler(native).TrySample(socket);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(98765u)]
    [InlineData(0x80000001u)]
    [InlineData(uint.MaxValue)]
    public void RetransmittedBytes_PreservesUnsignedCounter(uint bytes)
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        var native = new FakeNativeApi { BytesRetrans = bytes, RttUs = 0 };
        Assert.Equal(bytes, new TcpInfoRetransmissionSampler(native).TrySample(socket));
    }

    [Fact]
    public void RetransmittedBytes_UnavailableIsNull()
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        var unsupported = new FakeNativeApi { IsSupported = false };
        foreach (var native in new[] { unsupported, new FakeNativeApi { State = 1 },
                     new FakeNativeApi { BytesReturned = 87 },
                     new FakeNativeApi { Failure = new SocketException() } })
            Assert.Null(new TcpInfoRetransmissionSampler(native).TrySample(socket));
        Assert.Equal(0, unsupported.Queries);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(1500u)]
    [InlineData(uint.MaxValue - 1)] // no 32-bit overflow in the unit conversion
    public void Success_ConvertsMicroseconds(uint rttUs) =>
        Assert.Equal(TimeSpan.FromTicks(rttUs * 10L), Sample(new FakeNativeApi { RttUs = rttUs }));

    [Theory]
    [InlineData(0u, 1000u)]
    [InlineData(uint.MaxValue, 1000u)]
    [InlineData(1500u, uint.MaxValue)]
    public void NoSampleYet_IsUnknown_NotZero(uint rttUs, uint minRttUs) =>
        Assert.Null(Sample(new FakeNativeApi { RttUs = rttUs, MinRttUs = minRttUs }));

    [Theory]
    [InlineData(0u, false)] // CLOSED
    [InlineData(1u, false)] // LISTEN
    [InlineData(2u, false)] // SYN_SENT
    [InlineData(3u, false)] // SYN_RCVD
    [InlineData(4u, true)] // ESTABLISHED
    [InlineData(7u, true)] // CLOSE_WAIT: the peer finished first, the RTT is still real
    [InlineData(9u, true)] // LAST_ACK
    [InlineData(10u, false)] // TIME_WAIT
    [InlineData(11u, false)] // out of range
    public void OnlyConnectedStates_ReportARtt(uint state, bool expected) =>
        Assert.Equal(expected, Sample(new FakeNativeApi { State = state }) is not null);

    [Fact]
    public void UnsupportedOs_IsUnknown_AndNeverQueried()
    {
        var native = new FakeNativeApi { IsSupported = false };
        Assert.Null(Sample(native));
        Assert.Equal(0, native.Queries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(TcpInfoV0.TcpInfoV0Size - 1)]
    public void TruncatedResult_IsUnknown(int bytesReturned) =>
        Assert.Null(Sample(new FakeNativeApi { BytesReturned = bytesReturned }));

    [Fact]
    public void QueryFailure_IsUnknown()
    {
        foreach (Exception failure in new Exception[]
                 {
                     new SocketException((int)SocketError.InvalidArgument),
                     new SocketException((int)SocketError.OperationNotSupported),
                     new ObjectDisposedException("socket"),
                     new PlatformNotSupportedException(),
                 })
            Assert.Null(Sample(new FakeNativeApi { Failure = failure }));
    }

    [Fact]
    public void ControlCode_MatchesMstcpip() =>
        Assert.Equal(0xC0000000u | 0x18000000u | 39u, unchecked((uint)WindowsTcpInfoNativeApi.SioTcpInfo));

    /// <summary>
    /// The real API over loopback. On Windows this checks the control code and the structure
    /// layout against the OS (state, size, and BytesOut behind the RTT fields); it says nothing
    /// about RTT accuracy on physical NICs. Elsewhere it checks the unsupported path.
    /// </summary>
    [Fact]
    public async Task RealApi_OverLoopback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Assert.Null(new TcpInfoRttSampler().TrySample(client)); // not connected yet
        await client.ConnectAsync(listener.LocalEndpoint);
        using Socket server = await listener.AcceptSocketAsync();

        var native = new WindowsTcpInfoNativeApi();
        if (!native.IsSupported)
        {
            Assert.Null(new TcpInfoRttSampler().TrySample(client));
            return;
        }

        await client.SendAsync(new byte[1234]);
        await server.ReceiveAsync(new byte[1234]);

        var info = new byte[TcpInfoV0.TcpInfoV0Size];
        Assert.Equal(TcpInfoV0.TcpInfoV0Size, native.Query(client, info));
        Assert.Equal(TcpInfoV0.StateEstablished, BitConverter.ToUInt32(info, TcpInfoV0.StateOffset));
        Assert.Equal(1234ul, BitConverter.ToUInt64(info, 48)); // BytesOut

        uint? retransmitted = new TcpInfoRetransmissionSampler().TrySample(client);
        Assert.NotNull(retransmitted);
        output.WriteLine($"Loopback BytesRetrans = {retransmitted} bytes");

        // Loopback may legitimately be too fast to measure, so null is acceptable here.
        TimeSpan? rtt = new TcpInfoRttSampler().TrySample(client);
        Assert.True(rtt is null || (rtt > TimeSpan.Zero && rtt < TimeSpan.FromSeconds(5)), $"rtt={rtt}");
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Cli.Tests;

public class BenchmarkIPv6Tests
{
    private static readonly AdapterSource MixedAdapters = new(
        Adapter("LAN v6", 10, "2001:db8::10"),
        Adapter("LAN dual", 20, "192.0.2.20", "2001:db8::20"),
        Adapter("LAN v4", 30, "192.0.2.30"),
        Adapter("LAN link-local v6", 40, "192.0.2.40", "fe80::40"),
        Adapter("LAN mapped", 50, "192.0.2.50", "::ffff:192.0.2.50"),
        Adapter("Tailscale", 60, "2001:db8::60"));

    [Theory]
    [InlineData(true, null, null, "110,120")]
    [InlineData(true, "--nic", "v6", "110")]
    [InlineData(true, "--nic-exact", "LAN v6", "110")]
    [InlineData(true, "--nic-exact", "adapter-20", "120")]
    [InlineData(true, "--nic-exact", "120", "120")]
    [InlineData(false, null, null, "20,30,40,50")]
    [InlineData(false, "--nic-exact", "20", "20")]
    public async Task SelectedAdaptersUseTheRequestedFamily(bool ipv6, string? flag, string? specifier,
        string expectedIndices)
    {
        string host = ipv6 ? "::1" : "127.0.0.1";
        string[] familyFlag = ipv6 ? ["--ipv6"] : [];
        string[] selection = flag is null ? [] : [flag, specifier!];
        var args = new ArgMap(["--host", host, .. familyFlag, .. selection], "benchmark");
        var connector = new RecordingConnector();

        int result = await Program.CmdBenchmark(args, MixedAdapters, new MultiNicBenchmark(connector),
            TextWriter.Null, TextWriter.Null);

        Assert.Equal(1, result); // The recorder intentionally fails each connection.
        Assert.Equal(expectedIndices.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)),
            connector.Attempts.Select(a => a.Binding.InterfaceIndex).Distinct().Order());
        Assert.All(connector.Attempts, attempt =>
        {
            Assert.Equal(IPAddress.Parse(host), attempt.Remote.Address);
            Assert.Equal(attempt.Remote.AddressFamily, attempt.Binding.Family);
            Assert.False(attempt.Binding.LocalAddress.IsIPv4MappedToIPv6);
        });
    }

    [Theory]
    [InlineData("--nic", "LAN v4", "No candidate NICs with a usable IPv6 address")]
    [InlineData("--nic-exact", "20", "IPv6 ifIndex")]
    [InlineData("--nic-exact", "LAN v4", "no usable IPv6 address")]
    [InlineData("--nic-exact", "LAN link-local v6", "no usable IPv6 address")]
    [InlineData("--nic-exact", "LAN mapped", "no usable IPv6 address")]
    [InlineData("--nic-exact", "Tailscale", "virtual/VPN adapter")]
    public async Task IneligibleSelectionFailsBeforeConnecting(string flag, string specifier, string message)
    {
        var args = new ArgMap(["--host", "::1", "--ipv6", flag, specifier], "benchmark");
        var connector = new RecordingConnector();
        using var error = new StringWriter();

        Assert.Equal(2, await Program.CmdBenchmark(args, MixedAdapters, new MultiNicBenchmark(connector),
            TextWriter.Null, error));
        Assert.Contains(message, error.ToString());
        Assert.Empty(connector.Attempts);
    }

    [Theory]
    [InlineData(true, "127.0.0.1", "IPv6")]
    [InlineData(true, "::ffff:127.0.0.1", "IPv6")]
    [InlineData(false, "::1", "IPv4")]
    public async Task WrongFamilyLiteralFailsBeforeEitherDirectionConnects(bool ipv6, string host, string family)
    {
        string[] familyFlag = ipv6 ? ["--ipv6"] : [];
        var args = new ArgMap(["--host", host, .. familyFlag, "--direction", "both",
            "--port", "5201", "--source-port", "5202"], "benchmark");
        var connector = new RecordingConnector();

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            Program.CmdBenchmark(args, MixedAdapters, new MultiNicBenchmark(connector), TextWriter.Null, TextWriter.Null));
        Assert.Contains(family + " benchmark family", error.Message);
        Assert.Empty(connector.Attempts);
    }

    [IPv6LoopbackTheory]
    [InlineData("up", "::1", "--csv")]
    [InlineData("down", "localhost", "--json")]
    [InlineData("both", "localhost", "--json")]
    [InlineData("both", "::1", null)]
    public async Task LoopbackTransfersReachDirectionSpecificOutput(string direction, string host, string? format)
    {
        await using var sink = new TcpSink(IPAddress.IPv6Loopback, 0);
        await using var source = new TcpSource(IPAddress.IPv6Loopback, 0);
        sink.Start();
        source.Start();
        int port = direction == "down" ? source.Port : sink.Port;

        // Supply a fake physical adapter with a real loopback address. Keep the real TCP
        // connector and source bind, but do not attempt physical interface pinning.
        var adapters = new AdapterSource(Adapter("LAN test", 10, "::1"));
        var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false));
        string[] outputFlag = format is null ? [] : [format];
        // The measurement includes connection setup; allow time for CI scheduling and transfer.
        var args = new ArgMap(["--host", host, "--ipv6", "--nic-exact", "110", "--direction", direction,
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--source-port", source.Port.ToString(CultureInfo.InvariantCulture),
            "--connections", "1", "--duration", "5", .. outputFlag], "benchmark");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int result = await Program.CmdBenchmark(args, adapters, benchmark, output, error);

        Assert.True(result == 0, error.ToString());
        Assert.Equal(direction != "down", sink.BytesReceived > 0);
        Assert.Equal(direction != "up", source.BytesSent > 0);
        string report = output.ToString();
        if (format == "--csv")
        {
            string[] rows = report.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, rows.Length);
            Assert.StartsWith("NicName,LocalAddress,InterfaceIndex,", rows[0]);
            string[] nic = rows[1].Split(',');
            Assert.Equal("::1", nic[1]);
            Assert.Equal("110", nic[2]);
            Assert.Equal("1", nic[4]);
            Assert.True(long.Parse(nic[6], CultureInfo.InvariantCulture) > 0);
            Assert.Equal("0", nic[9]);
            Assert.Equal("Upload", nic[10]);
            Assert.StartsWith("TOTAL,", rows[2]);
        }
        else if (format == "--json")
        {
            using var json = JsonDocument.Parse(report);
            if (direction == "both")
            {
                Assert.Equal(2, json.RootElement.GetArrayLength());
                AssertJsonLeg(json.RootElement[0], sink.Port, "Upload", "BytesSent", "BytesReceived");
                AssertJsonLeg(json.RootElement[1], source.Port, "Download", "BytesReceived", "BytesSent");
            }
            else
            {
                AssertJsonLeg(json.RootElement, source.Port, "Download", "BytesReceived", "BytesSent");
            }
        }
        else
        {
            Assert.Contains("direction=Upload", report);
            Assert.Contains("direction=Download", report);
            Assert.Contains("MB sent", report);
            Assert.Contains("MB recv", report);
            Assert.Equal(2, report.Split(Environment.NewLine).Count(line => line.StartsWith("NIC ") && line.Contains("IPv6")));
            Assert.Equal(2, report.Split(Environment.NewLine).Count(line => line.StartsWith("LAN test ") && line.Contains("::1")));
        }
    }

    private static void AssertJsonLeg(JsonElement leg, int port, string direction, string active, string inactive)
    {
        Assert.Equal(port, leg.GetProperty("Port").GetInt32());
        Assert.Equal(direction, leg.GetProperty("Direction").GetString());
        var nic = Assert.Single(leg.GetProperty("PerNic").EnumerateArray());
        Assert.Equal("::1", nic.GetProperty("LocalAddress").GetString());
        Assert.Equal(110, nic.GetProperty("InterfaceIndex").GetInt32());
        Assert.Equal(1, nic.GetProperty("ConnectionsEstablished").GetInt32());
        long bytes = nic.GetProperty(active).GetInt64();
        Assert.True(bytes > 0);
        Assert.Equal(0, nic.GetProperty(inactive).GetInt64());
        Assert.Equal(bytes, leg.GetProperty("Totals").GetProperty("TotalTransferredBytes").GetInt64());
    }

    private static AdapterDescriptor Adapter(string name, int index, params string[] addresses) => new()
    {
        Id = $"adapter-{index}",
        Name = name,
        Description = name,
        InterfaceType = NetworkInterfaceType.Ethernet,
        OperationalStatus = OperationalStatus.Up,
        IPv4InterfaceIndex = index,
        IPv6InterfaceIndex = index + 100,
        UnicastAddresses = addresses.Select(IPAddress.Parse)
            .Select(ip => new IpAddressInfo(ip, ip.AddressFamily == AddressFamily.InterNetworkV6 ? 64 : 24))
            .ToArray(),
    };

    private sealed class AdapterSource(params AdapterDescriptor[] adapters) : INetworkAdapterSource
    {
        public IReadOnlyList<AdapterDescriptor> GetAdapters() => adapters;
    }

    private sealed class RecordingConnector : INicBoundConnector
    {
        public ConcurrentBag<(NicBinding Binding, IPEndPoint Remote)> Attempts { get; } = new();

        public Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Attempts.Add((binding, remote));
            throw new IOException("Synthetic connection failure.");
        }
    }

    private sealed class IPv6LoopbackTheoryAttribute : TheoryAttribute
    {
        public IPv6LoopbackTheoryAttribute()
        {
            if (!Socket.OSSupportsIPv6)
            {
                Skip = "IPv6 is disabled or unsupported.";
                return;
            }

            try
            {
                using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressFamilyNotSupported
                or SocketError.AddressNotAvailable or SocketError.ProtocolNotSupported)
            {
                Skip = $"IPv6 loopback is unavailable ({ex.SocketErrorCode}).";
            }
        }
    }
}

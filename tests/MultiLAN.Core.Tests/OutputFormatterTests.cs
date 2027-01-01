using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Models;
using MultiLAN.Core.Output;
using Xunit;

namespace MultiLAN.Core.Tests;

public class OutputFormatterTests
{
    [Fact]
    public void AdaptersJson_IsValidAndContainsFields()
    {
        var adapters = AdapterFilter.Classify(
            new[] { TestData.Adapter("Ethernet", "Killer E3100G 2.5 Gigabit Ethernet") }, new AdapterFilterOptions());
        string json = OutputFormatter.AdaptersToJson(adapters);

        using var doc = JsonDocument.Parse(json); // throws if invalid
        var first = doc.RootElement[0];
        Assert.Equal("Ethernet", first.GetProperty("Name").GetString());
        Assert.True(first.GetProperty("IsCandidate").GetBoolean());
        Assert.Equal(10, first.GetProperty("IPv4InterfaceIndex").GetInt32());
    }

    [Fact]
    public void AdaptersCsv_HasHeaderAndRow()
    {
        var adapters = AdapterFilter.Classify(
            new[] { TestData.Adapter("Ethernet", "Killer E3100G") }, new AdapterFilterOptions());
        string csv = OutputFormatter.AdaptersToCsv(adapters);
        string[] lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("Name,Description,", lines[0]);
        Assert.Equal(2, lines.Length);
        Assert.Contains("Ethernet", lines[1]);
    }

    [Fact]
    public void AdaptersCsv_AppendsPerAddressPrefixesAndPreservesLegacyFields()
    {
        var adapter = new AdapterInfo
        {
            Descriptor = new AdapterDescriptor
            {
                Id = "dual",
                Name = "Dual, NIC",
                Description = "Dual stack",
                IPv4InterfaceIndex = 10,
                IPv6InterfaceIndex = 110,
                InterfaceType = NetworkInterfaceType.Ethernet,
                OperationalStatus = OperationalStatus.Up,
                SpeedBitsPerSecond = 2_500_000_000,
                Mtu = 1500,
                MacAddress = "00:11:22:33:44:55",
                NetLuid = 42,
                UnicastAddresses =
                [
                    new(IPAddress.Parse("fe80::1234%110"), 64),
                    new(IPAddress.Parse("192.0.2.1"), 24),
                    new(IPAddress.Parse("2001:db8::1"), 128),
                    new(IPAddress.Parse("198.51.100.2"), 27),
                ],
            },
            IsCandidate = true,
        };

        string[] lines = OutputFormatter.AdaptersToCsv([adapter])
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();

        Assert.Equal(
            "Name,Description,IPv4Index,IPv6Index,Type,Status,LinkSpeedBps,Mtu,Mac,IsCandidate,IsVirtual,IPv4," +
            "ExclusionReason,ReceiveErrors,ReceiveDiscards,TransmitErrors,TransmitDiscards,ReceivePackets," +
            "TransmitPackets,IPv4Mtu,IPv6Mtu,NetLuid,IPv4Prefixes,IPv6Prefixes,ReceiveBytes,TransmitBytes," +
            "HardwareInterface", lines[0]);
        Assert.Equal(
            "\"Dual, NIC\",Dual stack,10,110,Ethernet,Up,2500000000,1500,00:11:22:33:44:55,true,false," +
            "192.0.2.1|198.51.100.2,,,,,,,,,,42,192.0.2.1/24|198.51.100.2/27,fe80::1234%110/64|2001:db8::1/128,,,",
            lines[1]);
    }

    [Theory]
    [InlineData("192.0.2.1", 32, "192.0.2.1/32", "")]
    [InlineData("fe80::1%7", 64, "", "fe80::1%7/64")]
    [InlineData(null, 0, "", "")]
    public void AdaptersCsv_LeavesMissingAddressFamiliesEmpty(
        string? address, int length, string expectedIPv4, string expectedIPv6)
    {
        var adapter = new AdapterInfo
        {
            Descriptor = new AdapterDescriptor
            {
                Id = "test",
                Name = "Test",
                Description = "Synthetic",
                UnicastAddresses = address is null ? [] : [new(IPAddress.Parse(address), length)],
            },
            IsCandidate = false,
        };

        string[] cells = OutputFormatter.AdaptersToCsv([adapter]).TrimEnd('\r', '\n').Split('\n')[1].Split(',');
        Assert.Equal(27, cells.Length);
        Assert.Equal(expectedIPv4, cells[^5]);
        Assert.Equal(expectedIPv6, cells[^4]);
    }

    [Fact]
    public void AdapterNetLuid_UsesFullDecimalPrecisionAndPreservesMissingValues()
    {
        var adapters = AdapterFilter.Classify(
            [
                new AdapterDescriptor { Id = "a", Name = "A", Description = "Resolved", NetLuid = ulong.MaxValue },
                new AdapterDescriptor { Id = "b", Name = "B", Description = "Missing" },
            ],
            new AdapterFilterOptions());

        const string maximum = "18446744073709551615";
        using var doc = JsonDocument.Parse(OutputFormatter.AdaptersToJson(adapters));
        Assert.Equal(maximum, doc.RootElement[0].GetProperty("NetLuid").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("NetLuid").ValueKind);
        Assert.Equal(
            ("Name,Description,Id,IPv4InterfaceIndex,IPv6InterfaceIndex,InterfaceType,Status,LinkSpeedBps,Mtu," +
             "MacAddress,IsCandidate,IsVirtual,ExclusionReason,UnicastAddresses,Gateways,Dns,ReceiveErrors," +
             "ReceiveDiscards,TransmitErrors,TransmitDiscards,ReceivePackets,TransmitPackets,IPv4Mtu,IPv6Mtu,NetLuid," +
             "ReceiveBytes,TransmitBytes,HardwareInterface").Split(','),
            doc.RootElement[0].EnumerateObject().Select(p => p.Name));

        string[] lines = OutputFormatter.AdaptersToCsv(adapters)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal("NetLuid", lines[0].Split(',')[21]);
        Assert.Equal(maximum, lines[1].Split(',')[21]);
        Assert.Equal(string.Empty, lines[2].Split(',')[21]);
    }

    [Fact]
    public void AdapterBytes_AppendTrailingColumnsAndDistinguishZeroFromUnknown()
    {
        var adapters = AdapterFilter.Classify(
            [
                new AdapterDescriptor { Id = "a", Name = "A", Description = "Measured", ReceiveBytes = 0, TransmitBytes = 5_000_000_000 },
                new AdapterDescriptor { Id = "b", Name = "B", Description = "Unknown" },
            ],
            new AdapterFilterOptions());

        using var doc = JsonDocument.Parse(OutputFormatter.AdaptersToJson(adapters));
        Assert.Equal("0", doc.RootElement[0].GetProperty("ReceiveBytes").GetRawText()); // measured zero, not null
        Assert.Equal("5000000000", doc.RootElement[0].GetProperty("TransmitBytes").GetRawText());
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("ReceiveBytes").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("TransmitBytes").ValueKind);

        string[] lines = OutputFormatter.AdaptersToCsv(adapters)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] header = lines[0].Split(',');
        Assert.Equal(27, header.Length);
        Assert.Equal("NetLuid", header[21]); // legacy positions preserved
        Assert.Equal("IPv4Prefixes", header[22]);
        Assert.Equal("IPv6Prefixes", header[23]);
        Assert.Equal("ReceiveBytes", header[24]);
        Assert.Equal("TransmitBytes", header[25]);
        Assert.Equal("HardwareInterface", header[26]); // diagnostics column appended last
        string[] rowA = lines[1].Split(',');
        Assert.Equal(27, rowA.Length);
        Assert.Equal("0", rowA[24]);
        Assert.Equal("5000000000", rowA[25]);
        Assert.Equal(string.Empty, rowA[26]); // hardware flag not read stays empty, never false
        string[] rowB = lines[2].Split(',');
        Assert.Equal(27, rowB.Length);
        Assert.Equal(string.Empty, rowB[24]); // unknown stays an empty cell, never 0
        Assert.Equal(string.Empty, rowB[25]);
        Assert.Equal(string.Empty, rowB[26]);
    }

    [Fact]
    public void Csv_QuotesFieldsWithCommas()
    {
        var adapters = AdapterFilter.Classify(
            new[] { TestData.Adapter("Ethernet, USB", "Realtek, Gaming 2.5GbE") }, new AdapterFilterOptions());
        string csv = OutputFormatter.AdaptersToCsv(adapters);
        Assert.Contains("\"Ethernet, USB\"", csv);
        Assert.Contains("\"Realtek, Gaming 2.5GbE\"", csv);
    }

    [Fact]
    public void BenchmarkJson_ReportsTotalsAndBasis()
    {
        var result = new BenchmarkResult
        {
            StartedAtUtc = DateTimeOffset.UtcNow,
            DurationSeconds = 10,
            Host = "192.168.1.50",
            Port = 5201,
            Strategy = "RoundRobin",
            PerNic = new[]
            {
                new NicBenchmarkResult { NicName = "A", LocalAddress = "192.168.1.10", InterfaceIndex = 10,
                    ConnectionsEstablished = 2, BytesSent = 1_000_000, Seconds = 10 },
                new NicBenchmarkResult { NicName = "B", LocalAddress = "192.168.1.11", InterfaceIndex = 11,
                    ConnectionsEstablished = 2, BytesSent = 2_000_000, Seconds = 10 },
            },
        };
        string json = OutputFormatter.BenchmarkToJson(result);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(3_000_000, doc.RootElement.GetProperty("Totals").GetProperty("TotalBytesSent").GetInt64());
        Assert.Contains("pktmon", doc.RootElement.GetProperty("MeasurementBasis").GetString());
    }

    [Fact]
    public void BenchmarkJson_Download_ReportsDirectionAndReceivedBytes()
    {
        var result = new BenchmarkResult
        {
            StartedAtUtc = DateTimeOffset.UtcNow,
            DurationSeconds = 10,
            Host = "192.168.1.50",
            Port = 5201,
            Strategy = "RoundRobin",
            Direction = BenchmarkDirection.Download,
            PerNic = new[]
            {
                new NicBenchmarkResult { NicName = "A", LocalAddress = "192.168.1.10", InterfaceIndex = 10,
                    ConnectionsEstablished = 2, BytesReceived = 4_000_000, Direction = BenchmarkDirection.Download, Seconds = 10 },
            },
        };
        string json = OutputFormatter.BenchmarkToJson(result);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("Download", doc.RootElement.GetProperty("Direction").GetString());
        var totals = doc.RootElement.GetProperty("Totals");
        Assert.Equal(4_000_000, totals.GetProperty("TotalBytesReceived").GetInt64());
        Assert.Equal(4_000_000, totals.GetProperty("TotalTransferredBytes").GetInt64());
        Assert.Equal(0, totals.GetProperty("TotalBytesSent").GetInt64());
        Assert.Contains("read", doc.RootElement.GetProperty("MeasurementBasis").GetString());

        var nic = doc.RootElement.GetProperty("PerNic")[0];
        Assert.Equal(4_000_000, nic.GetProperty("BytesReceived").GetInt64());
        Assert.Equal("Download", nic.GetProperty("Direction").GetString());
        // MbitsPerSecond is measured from the download bytes in download direction.
        Assert.True(nic.GetProperty("MbitsPerSecond").GetDouble() > 0);
    }

    [Fact]
    public void BenchmarkCsv_HasBackwardCompatibleHeaderPlusDownloadColumns()
    {
        var result = new BenchmarkResult
        {
            StartedAtUtc = DateTimeOffset.UtcNow,
            DurationSeconds = 10,
            Host = "192.168.1.50",
            Port = 5201,
            Strategy = "RoundRobin",
            Direction = BenchmarkDirection.Download,
            PerNic = new[]
            {
                new NicBenchmarkResult { NicName = "A", LocalAddress = "192.168.1.10", InterfaceIndex = 10,
                    ConnectionsEstablished = 2, BytesReceived = 4_000_000, Direction = BenchmarkDirection.Download, Seconds = 10 },
            },
        };
        string csv = OutputFormatter.BenchmarkToCsv(result);
        // AppendLine emits Environment.NewLine (CRLF on Windows), so strip any trailing CR
        // after splitting on '\n' to keep the header assertion platform-independent.
        string[] lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r')).ToArray();
        // Historical columns remain the leading prefix of the header (contract preserved).
        Assert.StartsWith("NicName,LocalAddress,InterfaceIndex,ConnectionsPlanned,ConnectionsEstablished,UnicastInterfaceApplied,BytesSent,MbitsPerSecond,Seconds", lines[0]);
        Assert.Contains(",Seconds,BytesReceived,Direction,", lines[0]);
        Assert.Contains("4000000", lines[1]);
        Assert.Contains("Download", lines[1]);
        Assert.Contains("TOTAL", lines[2]);
        Assert.Contains("Download", lines[2]);
    }

    [Fact]
    public void BenchmarkOutput_ReportsFailedConnectionsPerNicAndPerDirection()
    {
        static BenchmarkResult Leg(BenchmarkDirection direction, int failedA, int failedB) => new()
        {
            StartedAtUtc = DateTimeOffset.UtcNow,
            DurationSeconds = 10,
            Host = "192.168.1.50",
            Port = 5201,
            Strategy = "RoundRobin",
            Direction = direction,
            PerNic = new[]
            {
                new NicBenchmarkResult { NicName = "A", LocalAddress = "192.168.1.10", InterfaceIndex = 10, Direction = direction,
                    ConnectionsPlanned = 4, ConnectionsEstablished = 4, ConnectionsFailed = failedA, Seconds = 10 },
                new NicBenchmarkResult { NicName = "B", LocalAddress = "192.168.1.11", InterfaceIndex = 11, Direction = direction,
                    ConnectionsPlanned = 4, ConnectionsEstablished = 3, ConnectionsFailed = failedB, Seconds = 10 },
            },
        };
        var legs = new[] { Leg(BenchmarkDirection.Upload, 0, 1), Leg(BenchmarkDirection.Download, 2, 3) };

        using var doc = JsonDocument.Parse(OutputFormatter.BenchmarkToJson(legs));
        Assert.Equal(new[] { 1, 5 }, doc.RootElement.EnumerateArray()
            .Select(l => l.GetProperty("Totals").GetProperty("TotalConnectionsFailed").GetInt32()));
        Assert.Equal(new[] { 0, 1, 2, 3 }, doc.RootElement.EnumerateArray()
            .SelectMany(l => l.GetProperty("PerNic").EnumerateArray())
            .Select(n => n.GetProperty("ConnectionsFailed").GetInt32()));

        string[][] rows = (OutputFormatter.BenchmarkToCsv(legs[0]) + OutputFormatter.BenchmarkToCsv(legs[1], includeHeader: false))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split(',')).ToArray();
        // The whole header is the contract: failure counts retain their position before the appended peak.
        Assert.Equal("NicName,LocalAddress,InterfaceIndex,ConnectionsPlanned,ConnectionsEstablished,UnicastInterfaceApplied," +
            "BytesSent,MbitsPerSecond,Seconds,BytesReceived,Direction,ProcessCpuTimeMs,ProcessCpuPercentOfOneLogicalProcessor," +
            "ProcessCpuPercentOfAllLogicalProcessors,LogicalProcessorCount,ProcessWorkingSetStartBytes," +
            "ProcessWorkingSetEndBytes,ObservedRetransmittedBytes,RetransmissionObservations,ConnectionsFailed,PeakMbitsPerSecond," +
            "AvgTcpRttMs,TcpRttSamples",
            string.Join(",", rows[0]));
        Assert.All(rows, r => Assert.Equal(rows[0].Length, r.Length));
        // The RTT columns (VELO-256) trail the row, so ConnectionsFailed sits at ^4 now.
        Assert.Equal(new[] { "A Upload 0", "B Upload 1", "TOTAL Upload 1", "A Download 2", "B Download 3", "TOTAL Download 5" },
            rows.Skip(1).Select(r => $"{r[0]} {r[10]} {r[^4]}"));
    }

    private static EngineStatistics SampleEngineStatistics() => new()
    {
        GeneratedAtUtc = DateTimeOffset.UtcNow,
        Strategy = "LeastConnections",
        TotalConnections = 3,
        Pending = 0,
        Established = 1,
        Closed = 1,
        Failed = 1,
        Cancelled = 0,
        TotalBytesSent = 3_000_000,
        TotalBytesReceived = 1_500_000,
        AverageConnectLatency = TimeSpan.FromMilliseconds(12),
        MaxConnectLatency = TimeSpan.FromMilliseconds(20),
        PerNic = new[]
        {
            new NicStatistics
            {
                NicName = "NIC-A", LocalAddress = "192.168.1.10", InterfaceIndex = 10,
                ConnectionsEstablished = 1, ConnectionsClosed = 1, ConnectionsFailed = 1,
                ConnectAttempts = 4, BytesSent = 3_000_000, BytesReceived = 1_500_000,
                AverageConnectLatency = TimeSpan.FromMilliseconds(12),
                MaxConnectLatency = TimeSpan.FromMilliseconds(20),
            },
        },
        Failures = new[]
        {
            new ConnectionFailureInfo { ConnectionId = 2, NicName = "NIC-A", Reason = "SocketException: refused" },
        },
    };

    [Fact]
    public void EngineStatsJson_ReportsTotalsPerNicAndFailures()
    {
        string json = OutputFormatter.EngineStatsToJson(SampleEngineStatistics());
        using var doc = JsonDocument.Parse(json); // throws if invalid

        var totals = doc.RootElement.GetProperty("Totals");
        Assert.Equal(3, totals.GetProperty("TotalConnections").GetInt32());
        Assert.Equal(1, totals.GetProperty("Failed").GetInt32());
        Assert.Equal(3_000_000, totals.GetProperty("TotalBytesSent").GetInt64());
        Assert.Equal(12, totals.GetProperty("AverageConnectLatencyMs").GetDouble(), 3);

        var nic = doc.RootElement.GetProperty("PerNic")[0];
        Assert.Equal("NIC-A", nic.GetProperty("NicName").GetString());
        Assert.Equal(4, nic.GetProperty("ConnectAttempts").GetInt32());

        var failure = doc.RootElement.GetProperty("Failures")[0];
        Assert.Equal(2, failure.GetProperty("ConnectionId").GetInt32());
        Assert.Equal(JsonValueKind.Null, totals.GetProperty("AverageTcpRttMs").ValueKind); // unknown, not 0
        Assert.Equal(JsonValueKind.Null, nic.GetProperty("AverageTcpRttMs").ValueKind);
        Assert.Equal("SocketException: refused", failure.GetProperty("Reason").GetString());
    }

    [Fact]
    public void EngineStatsCsv_HasHeaderPerNicAndTotalRows()
    {
        string csv = OutputFormatter.EngineStatsToCsv(SampleEngineStatistics());
        string[] lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length); // header + one NIC + TOTAL
        Assert.StartsWith("NicName,LocalAddress,", lines[0]);
        Assert.Contains("NIC-A", lines[1]);
        Assert.Contains("TOTAL", lines[2]);
        Assert.Contains("3000000", lines[2]);
        Assert.EndsWith(",AvgConnectLatencyMs,MaxConnectLatencyMs,AvgTcpRttMs,TcpRttSamples", lines[0].TrimEnd());
        Assert.EndsWith(",12.000,20.000,,0", lines[1].TrimEnd()); // unknown RTT = empty field, not 0 ms
        Assert.EndsWith(",12.000,20.000,,0", lines[2].TrimEnd());
    }

    [Fact]
    public void EngineStats_ReportMeasuredRttSeparatelyFromConnectLatency()
    {
        var stats = new EngineStatistics
        {
            GeneratedAtUtc = DateTimeOffset.UnixEpoch,
            Strategy = "LeastConnections",
            AverageConnectLatency = TimeSpan.FromMilliseconds(12),
            AverageTcpRtt = TimeSpan.FromMilliseconds(3.25),
            TcpRttSamples = 2,
            PerNic = Array.Empty<NicStatistics>(),
            Failures = Array.Empty<ConnectionFailureInfo>(),
        };
        using var doc = JsonDocument.Parse(OutputFormatter.EngineStatsToJson(stats));
        JsonElement totals = doc.RootElement.GetProperty("Totals");
        Assert.Equal(3.25, totals.GetProperty("AverageTcpRttMs").GetDouble(), 3);
        Assert.Equal(2, totals.GetProperty("TcpRttSamples").GetInt32());
        Assert.Equal(12, totals.GetProperty("AverageConnectLatencyMs").GetDouble(), 3);
        Assert.EndsWith(",12.000,,3.250,2", OutputFormatter.EngineStatsToCsv(stats).TrimEnd());
    }
}

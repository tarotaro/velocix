using System.Text.Json;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Detection;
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
}

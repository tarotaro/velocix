using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using MultiLAN.Core.Benchmark;
using Xunit;

namespace MultiLAN.Cli.Tests;

public class SingleDirectionResultTests
{
    [Theory]
    [InlineData(BenchmarkDirection.Upload, "--json", 0, 0, true)]
    [InlineData(BenchmarkDirection.Download, "--csv", 0, 0, true)]
    [InlineData(BenchmarkDirection.Download, "--json", 1, 0, false)]
    [InlineData(BenchmarkDirection.Upload, "--csv", 1, 512, false)]
    [InlineData(BenchmarkDirection.Download, "--json", 1, 512, true)]
    public void WritesMeasurementAndReturnsTransferStatus(BenchmarkDirection direction, string format,
        int established, long bytes, bool connectionError)
    {
        var nic = new NicBenchmarkResult
        {
            NicName = "test,adapter", InterfaceIndex = 1, LocalAddress = "127.0.0.1", Direction = direction,
            ConnectionsPlanned = connectionError ? 2 : 1, ConnectionsEstablished = established,
            BytesSent = direction == BenchmarkDirection.Upload ? bytes : 0,
            BytesReceived = direction == BenchmarkDirection.Download ? bytes : 0,
            Errors = connectionError ? new[] { "connection refused" } : Array.Empty<string>(),
        };
        var result = new BenchmarkResult
        {
            StartedAtUtc = DateTimeOffset.UnixEpoch, DurationSeconds = 1, Host = "localhost",
            Port = 5201, Strategy = "RoundRobin", Direction = direction, PerNic = new[] { nic },
        };
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = Program.WriteSingleDirectionResult(result, new ArgMap(new[] { format }, "benchmark"), output, error);

        Assert.Equal(bytes == 0 ? 1 : 0, code);
        if (bytes == 0)
        {
            Assert.Contains($"{direction}: zero bytes transferred.", error.ToString());
            if (connectionError) Assert.Contains($"{direction} {nic.NicName}: connection refused", error.ToString());
        }
        else Assert.Empty(error.ToString());

        if (format == "--json")
        {
            using var json = JsonDocument.Parse(output.ToString());
            Assert.Equal(direction.ToString(), json.RootElement.GetProperty("Direction").GetString());
            Assert.Equal(bytes, json.RootElement.GetProperty("Totals").GetProperty("TotalTransferredBytes").GetInt64());
        }
        else
        {
            using var csv = new TextFieldParser(new StringReader(output.ToString()));
            csv.SetDelimiters(",");
            string[] header = csv.ReadFields()!;
            Assert.Equal(nic.NicName, csv.ReadFields()![0]);
            string[] total = csv.ReadFields()!;
            Assert.Equal(header.Length, total.Length);
            Assert.Equal("TOTAL", total[0]);
            Assert.Equal(direction.ToString(), total[Array.IndexOf(header, "Direction")]);
            string column = direction == BenchmarkDirection.Upload ? "BytesSent" : "BytesReceived";
            Assert.Equal(bytes.ToString(), total[Array.IndexOf(header, column)]);
            Assert.True(csv.EndOfData);
        }
    }
}

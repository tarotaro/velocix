using System.Globalization;
using System.Net;
using System.Text.Json;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using MultiLAN.Core.Output;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace MultiLAN.Cli.Tests;

public class NativeBenchmarkRttTests(ITestOutputHelper output)
{
    [WindowsTheory]
    [InlineData("upload")]
    [InlineData("download")]
    [InlineData("both")]
    public async Task NativeRttReachesBenchmarkOutput(string mode)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();

        // CLI discovery excludes loopback. Supply only the loopback binding, keeping the
        // real connector, socket transfers and default TCP_INFO sampler. On the real clock a busy
        // thread pool can hold the connection tasks back past the deadline, so the deadline fires
        // once every connection has transferred; the watchdog limits the run in real time.
        NicBinding[] bindings = [new("loopback", IPAddress.Loopback, 0)];
        var limit = TimeSpan.FromSeconds(60);
        bool both = mode == "both";
        var direction = mode == "download" ? BenchmarkDirection.Download : BenchmarkDirection.Upload;
        var options = new BenchmarkOptions
        {
            Host = IPAddress.Loopback.ToString(),
            Port = direction == BenchmarkDirection.Upload ? sink.Port : source.Port,
            DurationSeconds = 3,
            ConnectionCount = 2,
            Direction = direction,
            ConnectTimeout = limit,
        };
        int directions = both ? 2 : 1;
        var observer = new DeadlineAfterRtt(new NicBoundConnector(applyUnicastInterface: false),
            directions * options.ConnectionCount, directions, TimeSpan.FromSeconds(options.DurationSeconds));
        var benchmark = new MultiNicBenchmark(observer, new CurrentProcessResourceProbe(),
            socketIo: observer, deadlineTimeProvider: observer.Clock);

        using var watchdog = new CancellationTokenSource(limit);
        IReadOnlyList<BenchmarkResult> legs;
        try
        {
            // The second limit covers a run that does not respond to the watchdog's cancellation.
            legs = both
                ? await benchmark.RunBidirectionalAsync(bindings, options, source.Port, watchdog.Token)
                    .WaitAsync(limit + TimeSpan.FromSeconds(5))
                : [await benchmark.RunAsync(bindings, options, watchdog.Token).WaitAsync(limit + TimeSpan.FromSeconds(5))];
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            throw new XunitException($"{mode}: {limit.TotalSeconds} s limit reached; {observer.Progress}", ex);
        }
        finally
        {
            // xUnit shows this output for a failed test, whether the limit or an assertion failed it.
            foreach (string stage in observer.Stages) output.WriteLine(stage);
        }
        foreach (var leg in legs)
        {
            output.WriteLine(FormattableString.Invariant(
                $"{mode}/{leg.Direction}: {leg.TotalTransferredBytes} bytes transferred"));
            foreach (var nic in leg.PerNic)
            {
                output.WriteLine(FormattableString.Invariant(
                    $"  {nic.NicName}: {nic.TransferredBytes} bytes, {nic.TcpRttSamples}/{nic.ConnectionsEstablished} RTT samples, avg={nic.AverageTcpRtt?.TotalMilliseconds:R} ms"));
                foreach (var error in nic.Errors)
                    output.WriteLine($"  {nic.NicName}: {error}");
            }
        }
        Assert.Equal(both ? [BenchmarkDirection.Upload, BenchmarkDirection.Download] : new[] { direction },
            legs.Select(leg => leg.Direction));

        using var table = new StringWriter();
        string csv;
        string json;
        if (both)
        {
            foreach (var leg in legs) Program.PrintBenchmarkTable(leg, table);
            csv = string.Concat(legs.Select((leg, index) => OutputFormatter.BenchmarkToCsv(leg, includeHeader: index == 0)));
            json = OutputFormatter.BenchmarkToJson(legs);
        }
        else
        {
            void Write(string[] args, TextWriter writer)
            {
                using var error = new StringWriter();
                int exitCode = Program.WriteSingleDirectionResult(legs[0], new ArgMap(args, "benchmark"), writer, error);
                if (exitCode != 0)
                {
                    string format = args.Length == 0 ? "table" : args[0];
                    output.WriteLine($"{mode}/{legs[0].Direction} ({format}): exit code {exitCode}; stderr:");
                    output.WriteLine(error.ToString());
                }
                Assert.Equal(0, exitCode);
            }
            using var csvWriter = new StringWriter();
            using var jsonWriter = new StringWriter();
            Write([], table);
            Write(["--csv"], csvWriter);
            Write(["--json"], jsonWriter);
            csv = csvWriter.ToString();
            json = jsonWriter.ToString();
        }

        var tableLines = table.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var tableRows = tableLines.Where(line => line.StartsWith("loopback ") || line.StartsWith("TOTAL ")).ToArray();
        var csvLines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2 * legs.Count, tableRows.Length);
        Assert.Equal(1 + 2 * legs.Count, csvLines.Length);
        Assert.EndsWith(",AvgTcpRttMs,TcpRttSamples", csvLines[0]);

        using var report = JsonDocument.Parse(json);
        if (both) Assert.Equal(legs.Count, report.RootElement.GetArrayLength());

        for (int index = 0; index < legs.Count; index++)
        {
            var leg = legs[index];
            var nic = Assert.Single(leg.PerNic);
            Assert.Empty(nic.Errors);
            Assert.True(nic.TransferredBytes > 0);
            Assert.Equal(options.ConnectionCount, nic.ConnectionsEstablished);
            Assert.InRange(nic.TcpRttSamples, 1, nic.ConnectionsEstablished);
            double ms = Assert.IsType<TimeSpan>(nic.AverageTcpRtt).TotalMilliseconds;
            Assert.True(double.IsFinite(ms) && ms > 0);

            var jsonLeg = both ? report.RootElement[index] : report.RootElement;
            Assert.Equal(leg.Direction.ToString(), jsonLeg.GetProperty("Direction").GetString());
            var jsonNic = Assert.Single(jsonLeg.GetProperty("PerNic").EnumerateArray());
            var jsonTotal = jsonLeg.GetProperty("Totals");
            Assert.Equal(nic.TransferredBytes, jsonTotal.GetProperty("TotalTransferredBytes").GetInt64());

            var expectedTableCell = $"{ms:F2} ms ({nic.TcpRttSamples}/{nic.ConnectionsEstablished})";
            Assert.Contains(tableLines, line => line.Contains($"direction={leg.Direction} "));
            foreach (var (offset, name, jsonRow) in new[] { (0, nic.NicName, jsonNic), (1, "TOTAL", jsonTotal) })
            {
                Assert.StartsWith(name + " ", tableRows[2 * index + offset]);
                Assert.EndsWith(expectedTableCell, tableRows[2 * index + offset]);

                var fields = csvLines[1 + 2 * index + offset].Split(',');
                Assert.Equal(name, fields[0]);
                Assert.Equal(leg.Direction.ToString(), fields[10]);
                Assert.Equal(ms.ToString("F3", CultureInfo.InvariantCulture), fields[^2]);
                Assert.Equal(nic.TcpRttSamples.ToString(CultureInfo.InvariantCulture), fields[^1]);

                Assert.Equal(ms, jsonRow.GetProperty("AverageTcpRttMs").GetDouble());
                Assert.Equal(nic.TcpRttSamples, jsonRow.GetProperty("TcpRttSamples").GetInt32());
            }
        }

        // A download also ends normally when the source closes, even if a connection moved nothing.
        // Checked last, so the more specific failures above are reported first.
        Assert.True(observer.Fired, $"{mode}: the run ended before the deadline fired; {observer.Progress}");
    }

    private sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
                Skip = "Native TCP_INFO requires Windows 10 version 1703 or later.";
        }
    }
}

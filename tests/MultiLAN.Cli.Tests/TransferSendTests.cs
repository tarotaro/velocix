using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Cli.Tests;

public class TransferSendTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("--json", false)]
    [InlineData("--json", true)]
    [InlineData("--csv", false)]
    [InlineData("--csv", true)]
    public async Task ReportsStatsAndExitCodeAfterSending(string format, bool failOneSend)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var binding = new NicBinding("loopback", IPAddress.Loopback, 0);
        await using var engine = new ConnectionEngine([binding]);
        var opened = await engine.OpenManyAsync(2, (IPEndPoint)listener.LocalEndpoint);
        Assert.Equal(2, opened.Count);
        if (failOneSend) opened[0].ShutdownSend();

        using var output = new StringWriter();
        int code = await Program.SendTransferAsync(engine, opened, 1, Stopwatch.StartNew(),
            new ArgMap(format.Length == 0 ? [] : [format], "transfer"), output);

        string stats = output.ToString();
        int sent = failOneSend ? 1 : 2;
        int failed = failOneSend ? 1 : 0;
        if (format == "--json")
        {
            using var json = JsonDocument.Parse(stats);
            var totals = json.RootElement.GetProperty("Totals");
            Assert.Equal(sent, totals.GetProperty("TotalBytesSent").GetInt32());
            Assert.Equal(failed, totals.GetProperty("Failed").GetInt32());
        }
        else if (format == "--csv")
        {
            string[] rows = stats.TrimEnd().Split(Environment.NewLine);
            Assert.Equal(3, rows.Length);
            Assert.StartsWith("NicName,", rows[0]);
            Assert.StartsWith("TOTAL,", rows[2]);
            Assert.Equal(failed.ToString(), rows[2].Split(',')[5]);
            Assert.Equal(sent.ToString(), rows[2].Split(',')[8]);
        }
        else
        {
            Assert.Contains($"failed={failed}", stats);
            Assert.Equal(failOneSend, stats.Contains("! send:"));
        }
        Assert.Equal(failOneSend ? 2 : 0, code);
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Models;

namespace MultiLAN.Core.Output;

/// <summary>Serializes adapter listings and benchmark results to JSON and CSV.</summary>
public static class OutputFormatter
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string AdaptersToJson(IReadOnlyList<AdapterInfo> adapters)
    {
        var dto = adapters.Select(a => new
        {
            a.Name,
            a.Description,
            a.Descriptor.Id,
            IPv4InterfaceIndex = a.Descriptor.IPv4InterfaceIndex,
            IPv6InterfaceIndex = a.Descriptor.IPv6InterfaceIndex,
            InterfaceType = a.Descriptor.InterfaceType.ToString(),
            Status = a.Descriptor.OperationalStatus.ToString(),
            LinkSpeedBps = a.Descriptor.SpeedBitsPerSecond,
            a.Descriptor.Mtu,
            a.Descriptor.MacAddress,
            a.IsCandidate,
            a.IsVirtual,
            a.ExclusionReason,
            UnicastAddresses = a.Descriptor.UnicastAddresses
                .Select(u => new { Address = u.Address.ToString(), u.PrefixLength }).ToList(),
            Gateways = a.Descriptor.GatewayAddresses.Select(g => g.ToString()).ToList(),
            Dns = a.Descriptor.DnsAddresses.Select(d => d.ToString()).ToList(),
            // Cumulative OS counters; null = could not be read, 0 = measured zero.
            a.Descriptor.ErrorCounters.ReceiveErrors,
            a.Descriptor.ErrorCounters.ReceiveDiscards,
            a.Descriptor.ErrorCounters.TransmitErrors,
            a.Descriptor.ErrorCounters.TransmitDiscards,
            a.Descriptor.ReceivePackets,
            a.Descriptor.TransmitPackets,
            a.Descriptor.IPv4Mtu,
            a.Descriptor.IPv6Mtu,
            // A decimal string preserves all 64 bits in JSON consumers.
            NetLuid = a.Descriptor.NetLuid?.ToString(CultureInfo.InvariantCulture),
            // Cumulative bytes per direction; null = could not be read, 0 = measured zero.
            a.Descriptor.ReceiveBytes,
            a.Descriptor.TransmitBytes,
            // Physical-hardware backing (Windows only); null = not reported / unavailable.
            HardwareInterface = a.Descriptor.HardwareInterface,
        });
        return JsonSerializer.Serialize(dto, JsonOpts);
    }

    public static string AdaptersToCsv(IReadOnlyList<AdapterInfo> adapters)
    {
        var sb = new StringBuilder();
        // Append diagnostic columns to preserve existing field positions. Empty means unavailable.
        sb.AppendLine("Name,Description,IPv4Index,IPv6Index,Type,Status,LinkSpeedBps,Mtu,Mac,IsCandidate,IsVirtual,IPv4,ExclusionReason,ReceiveErrors,ReceiveDiscards,TransmitErrors,TransmitDiscards,ReceivePackets,TransmitPackets,IPv4Mtu,IPv6Mtu,NetLuid,IPv4Prefixes,IPv6Prefixes,ReceiveBytes,TransmitBytes,HardwareInterface");
        foreach (var a in adapters)
        {
            var addresses = a.Descriptor.UnicastAddresses;
            var ipv4 = addresses.Where(u => u.IsIPv4);
            var ipv6 = addresses.Where(u => u.IsIPv6);
            sb.AppendLine(string.Join(",",
                Csv(a.Name), Csv(a.Description),
                a.Descriptor.IPv4InterfaceIndex.ToString(CultureInfo.InvariantCulture),
                a.Descriptor.IPv6InterfaceIndex.ToString(CultureInfo.InvariantCulture),
                Csv(a.Descriptor.InterfaceType.ToString()), Csv(a.Descriptor.OperationalStatus.ToString()),
                a.Descriptor.SpeedBitsPerSecond.ToString(CultureInfo.InvariantCulture),
                a.Descriptor.Mtu.ToString(CultureInfo.InvariantCulture),
                Csv(a.Descriptor.MacAddress),
                a.IsCandidate ? "true" : "false", a.IsVirtual ? "true" : "false",
                Csv(string.Join("|", ipv4.Select(u => u.Address.ToString()))), Csv(a.ExclusionReason),
                Counter(a.Descriptor.ErrorCounters.ReceiveErrors),
                Counter(a.Descriptor.ErrorCounters.ReceiveDiscards),
                Counter(a.Descriptor.ErrorCounters.TransmitErrors),
                Counter(a.Descriptor.ErrorCounters.TransmitDiscards),
                Counter(a.Descriptor.ReceivePackets),
                Counter(a.Descriptor.TransmitPackets),
                Optional(a.Descriptor.IPv4Mtu), Optional(a.Descriptor.IPv6Mtu),
                Optional(a.Descriptor.NetLuid),
                Csv(Prefixes(ipv4)), Csv(Prefixes(ipv6)),
                Counter(a.Descriptor.ReceiveBytes), Counter(a.Descriptor.TransmitBytes),
                Flag(a.Descriptor.HardwareInterface)));
        }
        return sb.ToString();
    }

    private static string Prefixes(IEnumerable<IpAddressInfo> addresses) =>
        string.Join("|", addresses.Select(u => $"{u.Address}/{u.PrefixLength.ToString(CultureInfo.InvariantCulture)}"));

    private static string Counter(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static string Flag(bool? value) => value is null ? "" : (value.Value ? "true" : "false");

    public static string BenchmarkToJson(BenchmarkResult result)
        => JsonSerializer.Serialize(BenchmarkDto(result), JsonOpts);

    public static string BenchmarkToJson(IReadOnlyList<BenchmarkResult> directions)
        => JsonSerializer.Serialize(directions.Select(BenchmarkDto), JsonOpts);

    private static object BenchmarkDto(BenchmarkResult result)
    {
        return new
        {
            result.StartedAtUtc,
            result.DurationSeconds,
            result.Host,
            result.Port,
            result.Strategy,
            Direction = result.Direction.ToString(),
            result.MeasurementBasis,
            Totals = new
            {
                result.TotalBytesSent,
                result.TotalBytesReceived,
                result.TotalTransferredBytes,
                result.TotalMbitsPerSecond,
                result.TotalConnectionsEstablished,
                result.ObservedRetransmittedBytes,
                result.RetransmissionObservations,
                // VELO-256: OS-measured connection RTT; null (JSON null) when nothing was
                // sampled — an unmeasurable OS must not read as 0 ms.
                AverageTcpRttMs = result.AverageTcpRtt?.TotalMilliseconds,
                result.TcpRttSamples,
                result.TotalConnectionsFailed,
                result.TotalPeakMbitsPerSecond,
            },
            PerNic = result.PerNic.Select(n => new
            {
                n.NicName,
                n.LocalAddress,
                n.InterfaceIndex,
                n.ConnectionsPlanned,
                n.ConnectionsEstablished,
                n.UnicastInterfaceApplied,
                n.BytesSent,
                n.BytesReceived,
                n.TransferredBytes,
                Direction = n.Direction.ToString(),
                n.MbitsPerSecond,
                n.Errors,
                n.ObservedRetransmittedBytes,
                n.RetransmissionObservations,
                // VELO-256: per-NIC RTT, same convention as Totals (null when unsampled).
                AverageTcpRttMs = n.AverageTcpRtt?.TotalMilliseconds,
                n.TcpRttSamples,
                n.ConnectionsFailed,
                n.PeakMbitsPerSecond,
            }),
            // Process-wide, so it sits beside PerNic rather than inside it. null = not observed.
            ProcessUsage = result.ProcessUsage is { } u ? new
            {
                ProcessResourceUsage.MeasurementBasis,
                CpuTimeMs = u.CpuTime?.TotalMilliseconds,
                u.CpuPercentOfOneLogicalProcessor,
                u.CpuPercentOfAllLogicalProcessors,
                u.LogicalProcessorCount,
                u.WorkingSetStartBytes,
                u.WorkingSetEndBytes,
                u.Errors,
            } : null,
        };
    }

    public static string BenchmarkToCsv(BenchmarkResult result, bool includeHeader = true)
    {
        var sb = new StringBuilder();
        // BytesReceived and Direction are appended after the historical columns so existing
        // consumers that read the leading columns by position are unaffected. The process
        // columns follow for the same reason; they are process-wide, so only TOTAL carries
        // them and NIC rows leave them empty (summing the column must not multiply them).
        // ConnectionsFailed comes last, again to keep the earlier positions. The RTT columns
        // (VELO-256, same names as the engine-stats CSV) are appended after everything else;
        // an unsampled RTT stays an empty field, never a written 0.
        if (includeHeader) sb.AppendLine("NicName,LocalAddress,InterfaceIndex,ConnectionsPlanned,ConnectionsEstablished,UnicastInterfaceApplied,BytesSent,MbitsPerSecond,Seconds,BytesReceived,Direction," +
                      "ProcessCpuTimeMs,ProcessCpuPercentOfOneLogicalProcessor,ProcessCpuPercentOfAllLogicalProcessors," +
                     "LogicalProcessorCount,ProcessWorkingSetStartBytes,ProcessWorkingSetEndBytes,ObservedRetransmittedBytes,RetransmissionObservations,ConnectionsFailed,PeakMbitsPerSecond," +
                     "AvgTcpRttMs,TcpRttSamples");
        foreach (var n in result.PerNic)
        {
            sb.AppendLine(string.Join(",",
                Csv(n.NicName), Csv(n.LocalAddress),
                n.InterfaceIndex.ToString(CultureInfo.InvariantCulture),
                n.ConnectionsPlanned.ToString(CultureInfo.InvariantCulture),
                n.ConnectionsEstablished.ToString(CultureInfo.InvariantCulture),
                n.UnicastInterfaceApplied ? "true" : "false",
                n.BytesSent.ToString(CultureInfo.InvariantCulture),
                n.MbitsPerSecond.ToString("F3", CultureInfo.InvariantCulture),
                n.Seconds.ToString("F3", CultureInfo.InvariantCulture),
                n.BytesReceived.ToString(CultureInfo.InvariantCulture),
                Csv(n.Direction.ToString()),
                "", "", "", "", "", "",
                Optional(n.ObservedRetransmittedBytes),
                n.RetransmissionObservations.ToString(CultureInfo.InvariantCulture),
                n.ConnectionsFailed.ToString(CultureInfo.InvariantCulture),
                Optional(n.PeakMbitsPerSecond, "F3"),
                LatencyMs(n.AverageTcpRtt),
                n.TcpRttSamples.ToString(CultureInfo.InvariantCulture)));
        }
        ProcessResourceUsage? usage = result.ProcessUsage;
        sb.AppendLine(string.Join(",",
            Csv("TOTAL"), Csv(""), "", "",
            result.TotalConnectionsEstablished.ToString(CultureInfo.InvariantCulture),
            "", result.TotalBytesSent.ToString(CultureInfo.InvariantCulture),
            result.TotalMbitsPerSecond.ToString("F3", CultureInfo.InvariantCulture),
            result.DurationSeconds.ToString("F3", CultureInfo.InvariantCulture),
            result.TotalBytesReceived.ToString(CultureInfo.InvariantCulture),
            Csv(result.Direction.ToString()),
            Optional(usage?.CpuTime?.TotalMilliseconds, "F3"),
            Optional(usage?.CpuPercentOfOneLogicalProcessor, "F3"),
            Optional(usage?.CpuPercentOfAllLogicalProcessors, "F3"),
            Optional(usage?.LogicalProcessorCount),
            Optional(usage?.WorkingSetStartBytes),
            Optional(usage?.WorkingSetEndBytes),
            Optional(result.ObservedRetransmittedBytes),
            result.RetransmissionObservations.ToString(CultureInfo.InvariantCulture),
            result.TotalConnectionsFailed.ToString(CultureInfo.InvariantCulture),
            Optional(result.TotalPeakMbitsPerSecond, "F3"),
            LatencyMs(result.AverageTcpRtt),
            result.TcpRttSamples.ToString(CultureInfo.InvariantCulture)));
        return sb.ToString();
    }

    public static string EngineStatsToJson(EngineStatistics s)
    {
        var dto = new
        {
            s.GeneratedAtUtc,
            s.Strategy,
            Totals = new
            {
                s.TotalConnections,
                s.Pending,
                s.Established,
                s.Closed,
                s.Failed,
                s.Cancelled,
                s.TotalBytesSent,
                s.TotalBytesReceived,
                AverageConnectLatencyMs = s.AverageConnectLatency?.TotalMilliseconds,
                MaxConnectLatencyMs = s.MaxConnectLatency?.TotalMilliseconds,
                AverageTcpRttMs = s.AverageTcpRtt?.TotalMilliseconds,
                s.TcpRttSamples,
            },
            PerNic = s.PerNic.Select(n => new
            {
                n.NicName,
                n.LocalAddress,
                n.InterfaceIndex,
                n.ConnectionsEstablished,
                n.ConnectionsClosed,
                n.ConnectionsFailed,
                n.ConnectionsCancelled,
                n.ConnectAttempts,
                n.BytesSent,
                n.BytesReceived,
                AverageConnectLatencyMs = n.AverageConnectLatency?.TotalMilliseconds,
                MaxConnectLatencyMs = n.MaxConnectLatency?.TotalMilliseconds,
                AverageTcpRttMs = n.AverageTcpRtt?.TotalMilliseconds,
                n.TcpRttSamples,
            }),
            Failures = s.Failures.Select(f => new { f.ConnectionId, f.NicName, f.Reason }),
        };
        return JsonSerializer.Serialize(dto, JsonOpts);
    }

    public static string EngineStatsToCsv(EngineStatistics s)
    {
        var sb = new StringBuilder();
        // New columns go at the end: consumers may read the earlier ones by position.
        sb.AppendLine("NicName,LocalAddress,InterfaceIndex,Established,Closed,Failed,Cancelled,Attempts,BytesSent,BytesReceived,AvgConnectLatencyMs,MaxConnectLatencyMs,AvgTcpRttMs,TcpRttSamples");
        foreach (var n in s.PerNic)
        {
            sb.AppendLine(string.Join(",",
                Csv(n.NicName), Csv(n.LocalAddress),
                n.InterfaceIndex.ToString(CultureInfo.InvariantCulture),
                n.ConnectionsEstablished.ToString(CultureInfo.InvariantCulture),
                n.ConnectionsClosed.ToString(CultureInfo.InvariantCulture),
                n.ConnectionsFailed.ToString(CultureInfo.InvariantCulture),
                n.ConnectionsCancelled.ToString(CultureInfo.InvariantCulture),
                n.ConnectAttempts.ToString(CultureInfo.InvariantCulture),
                n.BytesSent.ToString(CultureInfo.InvariantCulture),
                n.BytesReceived.ToString(CultureInfo.InvariantCulture),
                LatencyMs(n.AverageConnectLatency), LatencyMs(n.MaxConnectLatency),
                LatencyMs(n.AverageTcpRtt), n.TcpRttSamples.ToString(CultureInfo.InvariantCulture)));
        }
        sb.AppendLine(string.Join(",",
            Csv("TOTAL"), Csv(""), "",
            s.Established.ToString(CultureInfo.InvariantCulture),
            s.Closed.ToString(CultureInfo.InvariantCulture),
            s.Failed.ToString(CultureInfo.InvariantCulture),
            s.Cancelled.ToString(CultureInfo.InvariantCulture),
            "",
            s.TotalBytesSent.ToString(CultureInfo.InvariantCulture),
            s.TotalBytesReceived.ToString(CultureInfo.InvariantCulture),
            LatencyMs(s.AverageConnectLatency), LatencyMs(s.MaxConnectLatency),
            LatencyMs(s.AverageTcpRtt), s.TcpRttSamples.ToString(CultureInfo.InvariantCulture)));
        return sb.ToString();
    }

    /// <summary>Empty field for a missing value: a written 0 would read as a measurement.</summary>
    private static string Optional<T>(T? value, string? format = null) where T : struct, IFormattable =>
        value?.ToString(format, CultureInfo.InvariantCulture) ?? string.Empty;

    private static string LatencyMs(TimeSpan? value) =>
        value?.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>RFC 4180 field quoting.</summary>
    private static string Csv(string? value)
    {
        value ??= string.Empty;
        bool needsQuote = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}

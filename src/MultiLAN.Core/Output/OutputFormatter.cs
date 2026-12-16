using System.Globalization;
using System.Text;
using System.Text.Json;
using MultiLAN.Core.Benchmark;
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
        });
        return JsonSerializer.Serialize(dto, JsonOpts);
    }

    public static string AdaptersToCsv(IReadOnlyList<AdapterInfo> adapters)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Name,Description,IPv4Index,IPv6Index,Type,Status,LinkSpeedBps,Mtu,Mac,IsCandidate,IsVirtual,IPv4,ExclusionReason");
        foreach (var a in adapters)
        {
            string ipv4 = string.Join("|", a.Descriptor.UnicastAddresses.Where(u => u.IsIPv4).Select(u => u.Address.ToString()));
            sb.AppendLine(string.Join(",",
                Csv(a.Name), Csv(a.Description),
                a.Descriptor.IPv4InterfaceIndex.ToString(CultureInfo.InvariantCulture),
                a.Descriptor.IPv6InterfaceIndex.ToString(CultureInfo.InvariantCulture),
                Csv(a.Descriptor.InterfaceType.ToString()), Csv(a.Descriptor.OperationalStatus.ToString()),
                a.Descriptor.SpeedBitsPerSecond.ToString(CultureInfo.InvariantCulture),
                a.Descriptor.Mtu.ToString(CultureInfo.InvariantCulture),
                Csv(a.Descriptor.MacAddress),
                a.IsCandidate ? "true" : "false", a.IsVirtual ? "true" : "false",
                Csv(ipv4), Csv(a.ExclusionReason)));
        }
        return sb.ToString();
    }

    public static string BenchmarkToJson(BenchmarkResult result)
    {
        var dto = new
        {
            result.StartedAtUtc,
            result.DurationSeconds,
            result.Host,
            result.Port,
            result.Strategy,
            result.MeasurementBasis,
            Totals = new
            {
                result.TotalBytesSent,
                result.TotalMbitsPerSecond,
                result.TotalConnectionsEstablished,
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
                n.MbitsPerSecond,
                n.Errors,
            }),
        };
        return JsonSerializer.Serialize(dto, JsonOpts);
    }

    public static string BenchmarkToCsv(BenchmarkResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine("NicName,LocalAddress,InterfaceIndex,ConnectionsPlanned,ConnectionsEstablished,UnicastInterfaceApplied,BytesSent,MbitsPerSecond,Seconds");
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
                n.Seconds.ToString("F3", CultureInfo.InvariantCulture)));
        }
        sb.AppendLine(string.Join(",",
            Csv("TOTAL"), Csv(""), "", "",
            result.TotalConnectionsEstablished.ToString(CultureInfo.InvariantCulture),
            "", result.TotalBytesSent.ToString(CultureInfo.InvariantCulture),
            result.TotalMbitsPerSecond.ToString("F3", CultureInfo.InvariantCulture),
            result.DurationSeconds.ToString("F3", CultureInfo.InvariantCulture)));
        return sb.ToString();
    }

    /// <summary>RFC 4180 field quoting.</summary>
    private static string Csv(string? value)
    {
        value ??= string.Empty;
        bool needsQuote = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}

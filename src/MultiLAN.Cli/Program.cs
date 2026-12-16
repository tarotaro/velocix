using System.Net;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;
using MultiLAN.Core.Output;

namespace MultiLAN.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0) { PrintUsage(); return 1; }

        var opts = new ArgMap(args.Skip(1).ToArray());
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "list" => CmdList(opts),
                "benchmark" => await CmdBenchmark(opts).ConfigureAwait(false),
                "sink" => await CmdSink(opts).ConfigureAwait(false),
                "-h" or "--help" or "help" => PrintUsageAnd(0),
                _ => Fail($"Unknown command '{args[0]}'."),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
    }

    private static int CmdList(ArgMap o)
    {
        var options = new AdapterFilterOptions
        {
            IncludeDown = o.Has("include-down"),
            IncludeWireless = o.Has("include-wireless"),
        };
        var discovery = new AdapterDiscovery(new SystemNetworkAdapterSource(), options);
        IReadOnlyList<AdapterInfo> all = discovery.GetAll();
        IReadOnlyList<AdapterInfo> shown = o.Has("all") ? all : all.Where(a => a.IsCandidate).ToList();

        if (o.Has("json")) Console.WriteLine(OutputFormatter.AdaptersToJson(shown));
        else if (o.Has("csv")) Console.Write(OutputFormatter.AdaptersToCsv(shown));
        else PrintAdaptersTable(shown);
        return 0;
    }

    private static async Task<int> CmdBenchmark(ArgMap o)
    {
        string? host = o.Value("host");
        if (host is null) return Fail("benchmark requires --host <ip|name>.");
        int port = o.Int("port", 5201);

        var discovery = new AdapterDiscovery(new SystemNetworkAdapterSource(),
            new AdapterFilterOptions { IncludeWireless = o.Has("include-wireless") });
        var candidates = discovery.GetCandidates();

        var bindings = new List<NicBinding>();
        foreach (var c in candidates)
        {
            var b = NicBinding.FromAdapterIPv4(c);
            if (b is not null) bindings.Add(b);
        }
        if (o.Value("nic") is { } nicFilter)
            bindings = bindings.Where(b => b.NicName.Contains(nicFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        if (bindings.Count == 0) return Fail("No candidate NICs with a usable IPv4 address were found.");

        var options = new BenchmarkOptions
        {
            Host = host,
            Port = port,
            ConnectionCount = o.Int("connections", 4),
            DurationSeconds = o.Int("duration", 10),
            Strategy = ParseStrategy(o.Value("strategy")),
            BufferSizeBytes = o.Int("buffer", 64 * 1024),
        };

        Console.Error.WriteLine($"Benchmarking {bindings.Count} NIC(s) -> {host}:{port}, " +
                                $"{options.ConnectionCount} conns, {options.DurationSeconds}s, {options.Strategy}...");

        var result = await new MultiNicBenchmark().RunAsync(bindings, options).ConfigureAwait(false);

        if (o.Has("json")) Console.WriteLine(OutputFormatter.BenchmarkToJson(result));
        else if (o.Has("csv")) Console.Write(OutputFormatter.BenchmarkToCsv(result));
        else PrintBenchmarkTable(result);
        return 0;
    }

    private static async Task<int> CmdSink(ArgMap o)
    {
        int port = o.Int("port", 5201);
        var address = o.Value("bind") is { } b ? IPAddress.Parse(b) : IPAddress.Any;
        await using var sink = new TcpSink(address, port);
        sink.Start();
        Console.Error.WriteLine($"TCP sink listening on {address}:{sink.Port}. Press Ctrl+C to stop.");
        var tcs = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };
        await tcs.Task.ConfigureAwait(false);
        Console.Error.WriteLine($"Received {sink.BytesReceived} bytes total.");
        return 0;
    }

    private static LoadBalancingStrategy ParseStrategy(string? s) => s?.ToLowerInvariant() switch
    {
        null or "roundrobin" or "rr" => LoadBalancingStrategy.RoundRobin,
        "weighted" or "wrr" => LoadBalancingStrategy.WeightedByLinkSpeed,
        "leastconn" or "lc" => LoadBalancingStrategy.LeastConnections,
        _ => throw new ArgumentException($"Unknown strategy '{s}'."),
    };

    private static void PrintAdaptersTable(IReadOnlyList<AdapterInfo> adapters)
    {
        Console.WriteLine($"{"NAME",-24} {"TYPE",-14} {"STATUS",-10} {"SPEED(Mbps)",12} {"CANDIDATE",10}  IPv4");
        foreach (var a in adapters)
        {
            string ipv4 = string.Join(",", a.Descriptor.UnicastAddresses.Where(u => u.IsIPv4).Select(u => u.Address));
            double mbps = a.Descriptor.SpeedBitsPerSecond > 0 ? a.Descriptor.SpeedBitsPerSecond / 1_000_000.0 : 0;
            string cand = a.IsCandidate ? "yes" : "no";
            Console.WriteLine($"{Trim(a.Name, 24),-24} {Trim(a.Descriptor.InterfaceType.ToString(), 14),-14} " +
                              $"{a.Descriptor.OperationalStatus,-10} {mbps,12:F0} {cand,10}  {ipv4}" +
                              (a.IsCandidate ? "" : $"  ({a.ExclusionReason})"));
        }
    }

    private static void PrintBenchmarkTable(BenchmarkResult r)
    {
        Console.WriteLine($"Host {r.Host}:{r.Port}  strategy={r.Strategy}  duration={r.DurationSeconds:F2}s");
        Console.WriteLine($"Basis: {r.MeasurementBasis}");
        Console.WriteLine($"{"NIC",-24} {"IPv4",-16} {"ifIdx",6} {"conn",5} {"unicastIF",10} {"MB",10} {"Mbps",10}");
        foreach (var n in r.PerNic)
        {
            Console.WriteLine($"{Trim(n.NicName, 24),-24} {n.LocalAddress,-16} {n.InterfaceIndex,6} " +
                              $"{n.ConnectionsEstablished,5} {(n.UnicastInterfaceApplied ? "yes" : "no"),10} " +
                              $"{n.BytesSent / 1_000_000.0,10:F1} {n.MbitsPerSecond,10:F1}");
            foreach (var e in n.Errors.Take(2)) Console.WriteLine($"    ! {e}");
        }
        Console.WriteLine($"{"TOTAL",-24} {"",-16} {"",6} {r.TotalConnectionsEstablished,5} {"",10} " +
                          $"{r.TotalBytesSent / 1_000_000.0,10:F1} {r.TotalMbitsPerSecond,10:F1}");
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static int Fail(string msg) { Console.Error.WriteLine($"error: {msg}"); return 2; }

    private static int PrintUsageAnd(int code) { PrintUsage(); return code; }

    private static void PrintUsage()
    {
        Console.WriteLine(
@"MultiLAN Accelerator CLI (Phase 1)

Usage:
  multilan list [--all] [--json|--csv] [--include-down] [--include-wireless]
      List detected adapters. Default shows only physical candidates.

  multilan benchmark --host <ip|name> [--port N] [--connections N] [--duration S]
                     [--strategy rr|weighted|leastconn] [--nic <substr>]
                     [--buffer BYTES] [--include-wireless] [--json|--csv]
      Open N TCP connections distributed across candidate NICs and measure
      per-NIC application-level throughput. Requires a reachable TCP sink
      (see 'sink' below, or an iperf3 server).

  multilan sink [--port N] [--bind <ip>]
      Run a local TCP sink that drains received bytes (for loopback/LAN tests).

Notes:
  * Throughput reported is application-level. Real-machine acceptance requires
    NIC-counter (Get-NetAdapterStatistics) / pktmon verification on Windows 11.");
    }
}

/// <summary>Tiny flag parser: --key value, or --flag (boolean).</summary>
internal sealed class ArgMap
{
    private readonly Dictionary<string, string?> _map = new(StringComparer.OrdinalIgnoreCase);

    public ArgMap(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            string key = args[i][2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                _map[key] = args[++i];
            }
            else
            {
                _map[key] = null;
            }
        }
    }

    public bool Has(string key) => _map.ContainsKey(key);
    public string? Value(string key) => _map.TryGetValue(key, out var v) ? v : null;
    public int Int(string key, int dflt) => Value(key) is { } v && int.TryParse(v, out int r) ? r : dflt;
}

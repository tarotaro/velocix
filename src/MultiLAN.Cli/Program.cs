using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Datagram;
using MultiLAN.Core.Net.Proxy;
using MultiLAN.Core.Net.Proxy.Server;
using MultiLAN.Core.Net.Relay;
using MultiLAN.Core.Output;

namespace MultiLAN.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0) { PrintUsage(); return 1; }

        string[] commandArgs = args.Skip(1).ToArray();
        string commandName = args[0].ToLowerInvariant();
        Func<ArgMap, Task<int>>? command = commandName switch
        {
            "list" => o => Task.FromResult(CmdList(o)),
            "benchmark" => CmdBenchmark,
            "transfer" => CmdTransfer,
            "relay" => CmdRelay,
            "relay-udp" => CmdRelayUdp,
            "proxy" => CmdProxy,
            "sink" => CmdSink,
            "source" => CmdSource,
            "-h" or "--help" or "help" => _ => Task.FromResult(PrintUsageAnd(0)),
            _ => null,
        };
        if (command is null) return Fail($"Unknown command '{args[0]}'.");

        // Must stay ahead of the command itself: ArgMap ignores options it does not know, so a
        // command that receives --help would simply run (sink/source would start listening).
        if (commandArgs.Any(IsHelpFlag)) return PrintUsageAnd(0);

        try
        {
            var options = new ArgMap(commandArgs, commandName);
            if (commandName is ("benchmark" or "transfer" or "relay" or "relay-udp" or "proxy")
                && options.HasBlankValue("nic"))
                return Fail("--nic requires a non-empty <substr> value.");

            // A missing/blank --nic-exact is rejected here as well, at the same entry point
            // as --nic (VELO-287), before NIC enumeration, DNS resolution, connections, or
            // listening — not only after discovery inside SelectNicBindings /
            // SelectDatagramBindings. HasBlankValue checks EVERY occurrence, so a missing
            // value cannot hide behind a later valid duplicate: '--nic-exact --nic-exact
            // Ethernet' would otherwise resolve the duplicate's value and silently proceed
            // with selection instead of erroring.
            if (commandName is ("benchmark" or "transfer" or "relay" or "relay-udp" or "proxy")
                && options.HasBlankValue("nic-exact"))
                return Fail("--nic-exact requires a non-empty <name|id|ifIndex> value.");

            // Reject missing/blank --bind at the entry, before CmdSink/CmdSource parse it and
            // start listening (VELO-288): a valueless '--bind' left Value("bind") unset so the
            // listener silently bound IPAddress.Any, and empty/whitespace values surfaced a
            // generic parse error instead of a specific diagnostic. HasBlankValue checks EVERY
            // occurrence, so a blank cannot hide behind a later valid duplicate: '--bind --bind
            // 127.0.0.1' would otherwise proceed on the duplicate's value.
            if (commandName is ("sink" or "source") && options.HasBlankValue("bind"))
                return Fail("--bind requires a non-empty <ip> value.");

            // Validate --strategy/--direction at the entry, before any command work (NIC
            // enumeration, DNS resolution, connections, listening): a valueless flag must be an
            // error, not a silent run with the default strategy/direction (VELO-285). Every
            // occurrence is checked, so a bad spec cannot hide behind a valid duplicate.
            if (commandName is ("benchmark" or "transfer" or "relay" or "relay-udp" or "proxy"))
            {
                if (options.HasBlankValue("strategy"))
                    return Fail("--strategy requires a non-empty <rr|weighted|leastconn|adaptive> value.");
                foreach (string? strategySpec in options.Values("strategy"))
                {
                    if (strategySpec is null) continue;
                    try { ParseStrategy(strategySpec); }
                    catch (ArgumentException ex) { return Fail(ex.Message); }
                    // benchmark rejects Adaptive at the entry as well (VELO-286): the static
                    // planner has no runtime feedback, and the rejection covers EVERY occurrence
                    // regardless of order, so an Adaptive spec cannot hide behind a valid
                    // duplicate ('--strategy rr --strategy adaptive') or vice versa.
                    if (commandName == "benchmark" &&
                        (strategySpec.Equals("adaptive", StringComparison.OrdinalIgnoreCase) ||
                         strategySpec.Equals("ad", StringComparison.OrdinalIgnoreCase)))
                        return Fail("benchmark does not support --strategy adaptive (it is a static planner " +
                                    "with no runtime feedback). Use 'transfer' or 'relay' for adaptive, or " +
                                    "choose rr|weighted|leastconn here.");
                }
                // Invalid --direction values are also rejected before discovery in CmdBenchmark,
                // which owns the 'both' form and its two-port requirements; the entry rejects
                // blanks and unambiguous typos in every occurrence, leaving 'both' to the command.
                if (commandName == "benchmark")
                {
                    if (options.HasBlankValue("direction"))
                        return Fail("--direction requires a non-empty <up|down|both> value.");
                    foreach (string? directionSpec in options.Values("direction"))
                        if (directionSpec is not null && !directionSpec.Equals("both", StringComparison.OrdinalIgnoreCase))
                            try { ParseDirection(directionSpec); }
                            catch (ArgumentException ex) { return Fail(ex.Message); }
                }
            }

            return await command(options).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
    }

    /// <summary>
    /// Matches in any position, even where ArgMap would read "-h" as the value of the preceding
    /// option ("--port -h"): showing help is always the safe interpretation.
    /// </summary>
    private static bool IsHelpFlag(string arg) =>
        arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("-h", StringComparison.OrdinalIgnoreCase);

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

    private static Task<int> CmdBenchmark(ArgMap o)
        => CmdBenchmark(o, new SystemNetworkAdapterSource(), new MultiNicBenchmark());

    internal static async Task<int> CmdBenchmark(ArgMap o, INetworkAdapterSource adapterSource,
        MultiNicBenchmark benchmark, TextWriter? output = null, TextWriter? error = null)
    {
        output ??= Console.Out;
        error ??= Console.Error;
        string? host = o.Value("host");
        if (host is null) return Fail("benchmark requires --host <ip|name>.", error);
        AddressFamily family = o.Has("ipv6") ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        int port = o.Int("port", 5201);

        // Validate the strategy up front — before NIC discovery — so the contract holds on a
        // host with no candidate NICs (e.g. headless CI): benchmark uses the static
        // ConnectionPlanner directly, which has no runtime feedback for Adaptive (it would
        // silently run the weighted prior and still label the report "Adaptive"). Reject it
        // rather than emit a misleading report; Adaptive is a runtime-feedback strategy
        // exposed on the engine-backed 'transfer'/'relay' commands. Every occurrence is
        // checked (VELO-286), matching the entry validation, so an Adaptive spec hidden
        // behind a valid duplicate is rejected here too for direct callers of this method.
        LoadBalancingStrategy strategy = ParseStrategy(o.Value("strategy"));
        if (o.Values("strategy").Any(s => s is not null &&
                (s.Equals("adaptive", StringComparison.OrdinalIgnoreCase) ||
                 s.Equals("ad", StringComparison.OrdinalIgnoreCase))))
            return Fail("benchmark does not support --strategy adaptive (it is a static planner " +
                        "with no runtime feedback). Use 'transfer' or 'relay' for adaptive, or " +
                        "choose rr|weighted|leastconn here.", error);

        // Validate --direction up front too — before NIC discovery — so an invalid value is a
        // clear error with exit 2 even on a host with no candidate NICs (headless Windows CI),
        // rather than being masked by the later "No candidate NICs" failure.
        bool both = string.Equals(o.Value("direction"), "both", StringComparison.OrdinalIgnoreCase);
        int sourcePort = o.Int("source-port", 0);
        if (both && (sourcePort is < 1 or > 65535 || sourcePort == port || port is < 1 or > 65535))
            return Fail("--direction both requires distinct --port and --source-port values from 1 to 65535.", error);
        BenchmarkDirection direction;
        try
        {
            direction = both ? BenchmarkDirection.Upload : ParseDirection(o.Value("direction"));
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message, error);
        }

        // VELO-289: Range-check the numeric options at entry — before NIC discovery, DNS, or
        // any connection attempt — so an out-of-range value (zero, negative, or a port outside
        // 1..65535) is a clear diagnostic naming the option with exit 2, instead of surfacing
        // later as a misleading failure. Every occurrence is checked, not just the last-wins
        // value (matching the VELO-286 strategy scan above), so an invalid value hidden behind
        // a valid duplicate is rejected too. '--source-port' keeps its existing rules — the
        // --direction both check above owns it, last-wins included — and that check keeps
        // precedence for --port under 'both'; hidden invalid duplicates are still caught here.
        // ArgMap already rejects non-integer and blank values at construction, so the TryParse
        // guards only skip what cannot occur. The checks live inside CmdBenchmark rather than
        // duplicated at the Main entry: the ordering proof (a fake adapter source counting
        // GetAdapters calls) needs this level, and direct callers get the same contract.
        // Only 'benchmark' is affected — other commands keep their own rules.
        if (o.Values("connections").Any(v => int.TryParse(v, out int connections) && connections < 1))
            return Fail("--connections must be >= 1.", error);
        if (o.Values("duration").Any(v => int.TryParse(v, out int duration) && duration < 1))
            return Fail("--duration must be >= 1.", error);
        // VELO-290: --duration is also capped at the .NET timer maximum
        // (BenchmarkOptions.MaxDurationSeconds seconds). A larger value cannot be armed as the
        // run deadline and would throw ArgumentOutOfRangeException from the CancellationTokenSource
        // only after discovery, DNS, and buffer allocation had run — reject it here instead,
        // scanning every occurrence like the checks above, before any preparation work.
        if (o.Values("duration").Any(v => int.TryParse(v, out int duration) && duration > BenchmarkOptions.MaxDurationSeconds))
            return Fail($"--duration must be <= {BenchmarkOptions.MaxDurationSeconds}.", error);
        if (o.Values("buffer").Any(v => int.TryParse(v, out int buffer) && buffer <= 0))
            return Fail("--buffer must be > 0.", error);
        if (o.Values("port").Any(v => int.TryParse(v, out int candidate) && candidate is < 1 or > 65535))
            return Fail("--port must be from 1 to 65535.", error);

        var discovery = new AdapterDiscovery(adapterSource,
            new AdapterFilterOptions { IncludeWireless = o.Has("include-wireless") });
        IReadOnlyList<AdapterInfo> adapters = discovery.GetAll();

        var bindings = new List<NicBinding>();
        var speeds = new Dictionary<NicBinding, long>();
        foreach (var c in adapters.Where(a => a.IsCandidate))
        {
            var b = NicBinding.FromAdapter(c, family);
            if (b is null) continue;
            bindings.Add(b);
            speeds[b] = c.Descriptor.SpeedBitsPerSecond;
        }

        (string? nicError, _, IReadOnlyList<NicBinding>? selected) = SelectNicBindings(o, adapters, bindings, family);
        if (nicError is not null) return Fail(nicError, error);
        if (selected!.Count == 0)
            return Fail($"No candidate NICs with a usable {FamilyName(family)} address were found.", error);

        var options = new BenchmarkOptions
        {
            Host = host,
            Port = port,
            ConnectionCount = o.Int("connections", 4),
            DurationSeconds = o.Int("duration", 10),
            Strategy = strategy,
            LinkSpeeds = speeds,
            BufferSizeBytes = o.Int("buffer", 64 * 1024),
            Direction = direction,
        };

        if (both)
        {
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                var results = await benchmark.RunBidirectionalAsync(selected, options, sourcePort, stop.Token);
                if (o.Has("json")) output.WriteLine(OutputFormatter.BenchmarkToJson(results));
                else if (o.Has("csv"))
                {
                    for (int i = 0; i < results.Count; i++)
                        output.Write(OutputFormatter.BenchmarkToCsv(results[i], includeHeader: i == 0));
                }
                else foreach (var leg in results) PrintBenchmarkTable(leg, output);

                foreach (var leg in results)
                {
                    if (leg.TotalTransferredBytes == 0) error.WriteLine($"{leg.Direction}: zero bytes transferred.");
                    foreach (var nic in leg.PerNic)
                        foreach (var message in nic.Errors)
                            error.WriteLine($"{leg.Direction} {nic.NicName}: {message}");
                }
                return results.Any(leg => leg.TotalTransferredBytes == 0 || leg.PerNic.Any(n => n.Errors.Count > 0)) ? 1 : 0;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                error.WriteLine("Bidirectional benchmark cancelled.");
                return 130;
            }
            finally { Console.CancelKeyPress -= cancel; }
        }

        string peer = direction == BenchmarkDirection.Download ? "source" : "sink";
        error.WriteLine($"Benchmarking {selected.Count} NIC(s) {(direction == BenchmarkDirection.Download ? "<-" : "->")} {host}:{port} ({peer}), " +
                                $"{options.ConnectionCount} conns, {options.DurationSeconds}s, {options.Strategy}, {direction}...");

        var result = await benchmark.RunAsync(selected, options).ConfigureAwait(false);

        return WriteSingleDirectionResult(result, o, output, error);
    }

    internal static int WriteSingleDirectionResult(BenchmarkResult result, ArgMap o, TextWriter output, TextWriter error)
    {
        if (o.Has("json")) output.WriteLine(OutputFormatter.BenchmarkToJson(result));
        else if (o.Has("csv")) output.Write(OutputFormatter.BenchmarkToCsv(result));
        else PrintBenchmarkTable(result, output);

        if (result.TotalTransferredBytes > 0) return 0;

        error.WriteLine($"{result.Direction}: zero bytes transferred.");
        foreach (var nic in result.PerNic)
            foreach (var message in nic.Errors)
                error.WriteLine($"{result.Direction} {nic.NicName}: {message}");
        return 1;
    }

    private static async Task<int> CmdTransfer(ArgMap o)
    {
        string? host = o.Value("host");
        if (host is null) return Fail("transfer requires --host <ip|name>.");
        int port = o.Int("port", 5201);
        int connections = o.Int("connections", 4);
        long bytesPerConnection = o.Long("bytes", 8L * 1024 * 1024);
        if (connections < 1) return Fail("--connections must be >= 1.");

        var discovery = new AdapterDiscovery(new SystemNetworkAdapterSource(),
            new AdapterFilterOptions { IncludeWireless = o.Has("include-wireless") });
        IReadOnlyList<AdapterInfo> adapters = discovery.GetAll();

        var bindings = new List<NicBinding>();
        var speeds = new Dictionary<string, long>();
        foreach (var c in adapters.Where(a => a.IsCandidate))
        {
            var b = NicBinding.FromAdapterIPv4(c);
            if (b is null) continue;
            bindings.Add(b);
            speeds[b.NicName] = c.Descriptor.SpeedBitsPerSecond;
        }

        (string? nicError, NicExactResolution? resolution, IReadOnlyList<NicBinding>? selected) =
            SelectNicBindings(o, adapters, bindings);
        if (nicError is not null) return Fail(nicError);
        bindings = selected!.ToList();
        if (resolution is { Outcome: NicExactOutcome.Found, Binding: { } exactBinding, Adapter: { } exactAdapter })
            speeds[exactBinding.NicName] = exactAdapter.Descriptor.SpeedBitsPerSecond;

        if (bindings.Count == 0) return Fail("No candidate NICs with a usable IPv4 address were found.");

        var options = new EngineOptions
        {
            Strategy = ParseStrategy(o.Value("strategy")),
            ConnectTimeout = TimeSpan.FromSeconds(o.Int("connect-timeout", 5)),
            MaxConnectAttempts = o.Int("attempts", 3),
            OperationTimeout = o.Has("op-timeout") ? TimeSpan.FromSeconds(o.Int("op-timeout", 30)) : null,
        };

        IPAddress remoteAddress;
        try
        {
            remoteAddress = await ResolveHostAsync(host).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail($"cannot resolve host '{host}': {ex.Message}");
        }
        var remote = new IPEndPoint(remoteAddress, port);

        ProxySettings proxy;
        try
        {
            proxy = await ParseProxyAsync(o).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
        INicBoundConnector connector = ProxyConnectorFactory.Create(proxy);

        string via = proxy.Kind == ProxyKind.Direct
            ? "direct"
            : $"{proxy.Kind} proxy {proxy.ProxyEndPoint}";
        Console.Error.WriteLine($"Transferring via {bindings.Count} NIC(s) [{via}] -> {host}:{port}, " +
                                $"{connections} conn(s), {bytesPerConnection} B/conn, {options.Strategy}...");

        Stopwatch sw = Stopwatch.StartNew();
        await using var engine = new ConnectionEngine(bindings, options, connector, speeds);

        IReadOnlyList<EngineConnection> opened = await engine.OpenManyAsync(connections, remote).ConfigureAwait(false);
        if (opened.Count == 0)
        {
            Console.Error.WriteLine("error: no connection could be opened.");
            foreach (ConnectionFailureInfo f in engine.Snapshot().Failures.Take(5))
                Console.Error.WriteLine($"  ! conn #{f.ConnectionId} [{f.NicName}]: {f.Reason}");
            return 2;
        }

        return await SendTransferAsync(engine, opened, bytesPerConnection, sw, o, Console.Out).ConfigureAwait(false);
    }

    internal static async Task<int> SendTransferAsync(ConnectionEngine engine, IReadOnlyList<EngineConnection> opened,
        long bytesPerConnection, Stopwatch sw, ArgMap o, TextWriter output)
    {
        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);
        var sendErrors = new ConcurrentBag<string>();

        var sendTasks = opened.Select(conn => Task.Run(async () =>
        {
            try
            {
                // SendUpToAsync limits the final chunk to the remaining size, so each
                // connection carries at most --bytes bytes (never chunk-rounded up).
                await conn.SendUpToAsync(payload, bytesPerConnection).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                sendErrors.Add($"conn #{conn.Statistics.Id} [{conn.Binding.NicName}]: {ex.GetType().Name}: {ex.Message}");
            }
        })).ToList();
        await Task.WhenAll(sendTasks).ConfigureAwait(false);

        foreach (EngineConnection conn in opened) conn.Close();
        sw.Stop();

        EngineStatistics stats = engine.Snapshot();
        if (o.Has("json")) output.WriteLine(OutputFormatter.EngineStatsToJson(stats));
        else if (o.Has("csv")) output.Write(OutputFormatter.EngineStatsToCsv(stats));
        else PrintEngineStats(stats, sw.Elapsed.TotalSeconds, sendErrors.ToArray(), output);
        return sendErrors.IsEmpty ? 0 : 2;
    }

    /// <summary>
    /// Shared NIC selection for <c>transfer</c> / <c>benchmark</c> (VELO-12): validates
    /// the <c>--nic</c> / <c>--nic-exact</c> argument pair and applies it to the candidate
    /// bindings. On success returns the selected bindings (all candidates when neither
    /// flag is given, the legacy substring matches for <c>--nic</c>, exactly one binding
    /// for <c>--nic-exact</c>) and the resolution when <c>--nic-exact</c> was used; on
    /// failure returns the error message so the caller can exit 2 before any traffic.
    /// </summary>
    private static (string? Error, NicExactResolution? Resolution, IReadOnlyList<NicBinding>? Bindings)
        SelectNicBindings(ArgMap o, IReadOnlyList<AdapterInfo> adapters, List<NicBinding> candidateBindings,
            AddressFamily family = AddressFamily.InterNetwork)
    {
        string? nicFilter = o.Value("nic");
        string? nicExact = o.Value("nic-exact");

        if (o.Has("nic-exact") && string.IsNullOrWhiteSpace(nicExact))
            return ("--nic-exact requires a non-empty <name|id|ifIndex> value.", null, null);

        if (NicSelection.ValidateMutuallyExclusive(nicFilter, nicExact) is { } conflict)
            return (conflict, null, null);

        if (nicExact is not null)
        {
            // Exact selection is resolved against all detected adapters (not just the
            // candidates) so a non-candidate match is reported distinctly from "not found".
            // This runs before host resolution and before any connection is opened.
            NicExactResolution resolution = NicSelection.ResolveExact(adapters, nicExact, family);
            if (resolution.Outcome != NicExactOutcome.Found)
                return (DescribeNicExactFailure(nicExact, resolution, family), null, null);
            return (null, resolution, new[] { resolution.Binding! });
        }

        if (nicFilter is not null)
            return (null, null, NicSelection.ApplyPartialFilter(candidateBindings, nicFilter));

        return (null, null, candidateBindings);
    }

    /// <summary>Builds the exit-2 error message for a failed <c>--nic-exact</c> resolution.</summary>
    private static string DescribeNicExactFailure(string specifier, NicExactResolution resolution,
        AddressFamily family = AddressFamily.InterNetwork) => resolution.Outcome switch
    {
        NicExactOutcome.NotFound =>
            $"--nic-exact '{specifier}' did not match any adapter. Matching is exact (case-insensitive) " +
            $"against the NIC name, the adapter Id, or the {FamilyName(family)} ifIndex. Use 'multilan list --all' to " +
            "see the available adapters and their identifiers.",
        NicExactOutcome.Ambiguous =>
            $"--nic-exact '{specifier}' matched {resolution.Matches.Count} adapters and is ambiguous: " +
            $"{string.Join(", ", resolution.Matches.Select(m => $"'{m.Name}' (ifIndex {NicSelection.InterfaceIndex(m.Descriptor, family)})"))}. " +
            $"Use the adapter Id or the {FamilyName(family)} ifIndex from 'multilan list --json' to select exactly one adapter.",
        NicExactOutcome.Excluded =>
            $"--nic-exact '{specifier}' matched adapter '{resolution.Adapter!.Name}' but it is not a usable " +
            $"candidate ({(string.IsNullOrWhiteSpace(resolution.Detail) ? "excluded by the adapter filter" : resolution.Detail)}). " +
            "Only physical candidates can be selected.",
        NicExactOutcome.NoUsableAddress =>
            $"--nic-exact '{specifier}' matched candidate '{resolution.Adapter!.Name}' but it has no usable " +
            $"{FamilyName(family)} address to bind.",
        _ => throw new UnreachableException($"unexpected --nic-exact outcome {resolution.Outcome}"),
    };

    private static string FamilyName(AddressFamily family) =>
        family == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";

    /// <summary>
    /// Parses the optional --proxy selection into a validated <see cref="ProxySettings"/>.
    /// With no --proxy flag the result is <see cref="ProxySettings.Direct"/> (unchanged
    /// behaviour). --proxy http|socks5 requires --proxy-host and --proxy-port.
    /// </summary>
    private static async Task<ProxySettings> ParseProxyAsync(ArgMap o)
    {
        string? kindText = o.Value("proxy");
        if (kindText is null) return ProxySettings.Direct;

        ProxyKind kind = kindText.ToLowerInvariant() switch
        {
            "http" or "httpconnect" or "connect" => ProxyKind.HttpConnect,
            "socks5" or "socks" => ProxyKind.Socks5,
            "direct" or "none" => ProxyKind.Direct,
            _ => throw new ArgumentException($"Unknown --proxy value '{kindText}' (use http|socks5)."),
        };
        if (kind == ProxyKind.Direct) return ProxySettings.Direct;

        string? proxyHost = o.Value("proxy-host");
        if (proxyHost is null)
            throw new ArgumentException("--proxy requires --proxy-host <ip|name>.");
        if (!o.Has("proxy-port"))
            throw new ArgumentException("--proxy requires --proxy-port <N>.");
        int proxyPort = o.Int("proxy-port", 0);

        IPAddress proxyAddress;
        try
        {
            proxyAddress = await ResolveHostAsync(proxyHost).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"cannot resolve proxy host '{proxyHost}': {ex.Message}");
        }

        int maxHandshake = o.Int("proxy-max-handshake", ProxySettings.DefaultMaxHandshakeResponseBytes);
        return ProxySettings.Create(kind, new IPEndPoint(proxyAddress, proxyPort), maxHandshake);
    }

    private static async Task<IPAddress> ResolveHostAsync(string host)
    {
        if (IPAddress.TryParse(host, out IPAddress? ip)) return ip;
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
               ?? addresses.First();
    }

    /// <summary>
    /// Runs the Phase 2 user-mode listen-side TCP relay (VELO-13): accepts local
    /// connections (loopback-only unless --allow-nonloopback) and forwards each one to an
    /// upstream endpoint through the NIC-pinned connection engine. This is an explicit,
    /// opt-in entry point; no existing command's default behaviour changes.
    /// </summary>
    private static async Task<int> CmdRelay(ArgMap o)
    {
        if (!o.Has("listen-port")) return Fail("relay requires --listen-port <N>.");
        int listenPort = o.Int("listen-port", -1);
        string? upstreamHost = o.Value("upstream-host");
        if (upstreamHost is null) return Fail("relay requires --upstream-host <ip|name>.");
        if (!o.Has("upstream-port")) return Fail("relay requires --upstream-port <N>.");
        int upstreamPort = o.Int("upstream-port", 0);

        IPAddress listenAddress;
        try
        {
            listenAddress = o.Value("listen-host") is { } lh ? IPAddress.Parse(lh) : IPAddress.Loopback;
        }
        catch (Exception ex)
        {
            return Fail($"invalid --listen-host: {ex.Message}");
        }

        var discovery = new AdapterDiscovery(new SystemNetworkAdapterSource(),
            new AdapterFilterOptions { IncludeWireless = o.Has("include-wireless") });
        IReadOnlyList<AdapterInfo> adapters = discovery.GetAll();

        var bindings = new List<NicBinding>();
        var speeds = new Dictionary<string, long>();
        foreach (var c in adapters.Where(a => a.IsCandidate))
        {
            var b = NicBinding.FromAdapterIPv4(c);
            if (b is null) continue;
            bindings.Add(b);
            speeds[b.NicName] = c.Descriptor.SpeedBitsPerSecond;
        }

        (string? nicError, NicExactResolution? resolution, IReadOnlyList<NicBinding>? selected) =
            SelectNicBindings(o, adapters, bindings);
        if (nicError is not null) return Fail(nicError);
        bindings = selected!.ToList();
        if (resolution is { Outcome: NicExactOutcome.Found, Binding: { } exactBinding, Adapter: { } exactAdapter })
            speeds[exactBinding.NicName] = exactAdapter.Descriptor.SpeedBitsPerSecond;

        if (bindings.Count == 0) return Fail("No candidate NICs with a usable IPv4 address were found.");

        IPAddress upstreamAddress;
        try
        {
            upstreamAddress = await ResolveHostAsync(upstreamHost).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail($"cannot resolve upstream host '{upstreamHost}': {ex.Message}");
        }

        TcpRelayOptions relayOptions;
        try
        {
            relayOptions = TcpRelayOptions.Create(
                new IPEndPoint(listenAddress, listenPort),
                new IPEndPoint(upstreamAddress, upstreamPort),
                maxConcurrentConnections: o.Int("max-connections", TcpRelayOptions.DefaultMaxConcurrentConnections),
                bufferSize: o.Int("buffer", TcpRelayOptions.DefaultBufferSize),
                connectTimeout: TimeSpan.FromSeconds(o.Int("connect-timeout", 5)),
                idleTimeout: o.Has("idle-timeout") ? TimeSpan.FromSeconds(o.Int("idle-timeout", 0)) : null,
                allowNonLoopbackListen: o.Has("allow-nonloopback"));
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }

        var engineOptions = new EngineOptions
        {
            Strategy = ParseStrategy(o.Value("strategy")),
            ConnectTimeout = relayOptions.ConnectTimeout,
            MaxConnectAttempts = o.Int("attempts", 3),
            OperationTimeout = relayOptions.IdleTimeout,
        };

        await using var engine = new ConnectionEngine(bindings, engineOptions, null, speeds);
        await using var relay = new TcpRelayListener(relayOptions, engine);
        relay.Start();

        Console.Error.WriteLine(
            $"Relay listening on {relay.ListenEndPoint} -> {upstreamHost}:{upstreamPort} via {bindings.Count} NIC(s) " +
            $"[{engineOptions.Strategy}], max {relayOptions.MaxConcurrentConnections} conn(s). Press Ctrl+C to stop.");
        if (relayOptions.AllowNonLoopbackListen && !IPAddress.IsLoopback(relayOptions.ListenEndPoint.Address))
            Console.Error.WriteLine(
                "warning: binding a non-loopback address exposes the relay beyond this host. " +
                "Ensure the upstream and access are intended.");

        var tcs = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };
        await tcs.Task.ConfigureAwait(false);

        TcpRelayStatistics stats = relay.Snapshot();
        Console.Error.WriteLine(
            $"Relay stopped. accepted={stats.AcceptedConnections} upstream-failures={stats.UpstreamConnectFailures} " +
            $"active={stats.ActiveConnections} c->u={stats.BytesClientToUpstream} B u->c={stats.BytesUpstreamToClient} B.");
        return 0;
    }

    /// <summary>
    /// Runs the user-mode UDP relay (Phase 6, VELO-52, ADR 0009/0014): receives datagrams on a
    /// loopback-by-default endpoint and relays each distinct client flow to one explicit upstream
    /// endpoint over a NIC-pinned UDP socket, distributing flows across candidate NICs. The listen
    /// address is loopback-only unless --allow-nonloopback is given; no WFP, driver, admin or
    /// Windows network configuration change is made, and only datagrams sent to the listen endpoint
    /// are touched (no DNS/DHCP/ARP/ND or implicit whole-traffic capture). QUIC is NOT implemented.
    /// </summary>
    private static async Task<int> CmdRelayUdp(ArgMap o)
    {
        if (!o.Has("listen-port")) return Fail("relay-udp requires --listen-port <N>.");
        int listenPort = o.Int("listen-port", -1);
        string? upstreamHost = o.Value("upstream-host");
        if (upstreamHost is null) return Fail("relay-udp requires --upstream-host <ip|name>.");
        if (!o.Has("upstream-port")) return Fail("relay-udp requires --upstream-port <N>.");
        int upstreamPort = o.Int("upstream-port", 0);

        IPAddress upstreamAddress;
        try
        {
            upstreamAddress = await ResolveHostAsync(upstreamHost).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail($"cannot resolve upstream host '{upstreamHost}': {ex.Message}");
        }

        // Flow NICs must match the upstream's address family (the binder enforces this), so the
        // candidate bindings are built for that family — IPv4 or IPv6 upstream, independently of
        // the listen side's family.
        AddressFamily upstreamFamily = upstreamAddress.AddressFamily;

        IPAddress listenAddress;
        try
        {
            listenAddress = o.Value("listen-host") is { } lh
                ? IPAddress.Parse(lh)
                : (o.Has("listen6") ? IPAddress.IPv6Loopback : IPAddress.Loopback);
        }
        catch (Exception ex)
        {
            return Fail($"invalid --listen-host: {ex.Message}");
        }

        var discovery = new AdapterDiscovery(new SystemNetworkAdapterSource(),
            new AdapterFilterOptions { IncludeWireless = o.Has("include-wireless") });
        IReadOnlyList<AdapterInfo> adapters = discovery.GetAll();

        (string? nicError, IReadOnlyList<NicBinding>? selected, Dictionary<string, long> speeds) =
            SelectDatagramBindings(o, adapters, upstreamFamily);
        if (nicError is not null) return Fail(nicError);
        List<NicBinding> bindings = selected!.ToList();
        if (bindings.Count == 0)
            return Fail($"No candidate NICs with a usable {(upstreamFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4")} address were found.");

        UdpRelayOptions relayOptions;
        try
        {
            relayOptions = UdpRelayOptions.Create(
                new IPEndPoint(listenAddress, listenPort),
                new IPEndPoint(upstreamAddress, upstreamPort),
                maxConcurrentFlows: o.Int("max-flows", UdpRelayOptions.DefaultMaxConcurrentFlows),
                datagramSize: o.Int("buffer", UdpRelayOptions.DefaultDatagramSize),
                idleTimeout: o.Has("idle-timeout") ? TimeSpan.FromSeconds(o.Int("idle-timeout", 0)) : null,
                allowNonLoopbackListen: o.Has("allow-nonloopback"));
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }

        LoadBalancingStrategy strategy = ParseStrategy(o.Value("strategy"));
        var selector = new DatagramFlowNicSelector(bindings, strategy, speeds);

        await using var relay = new UdpRelayListener(relayOptions, selector, new NicBoundDatagramBinder());
        try
        {
            relay.Start();
        }
        catch (SocketException ex)
        {
            return Fail($"cannot listen on {relayOptions.ListenEndPoint}: {ex.Message}");
        }

        Console.Error.WriteLine(
            $"UDP relay listening on {relay.ListenEndPoint} -> {upstreamHost}:{upstreamPort} via {bindings.Count} NIC(s) " +
            $"[{strategy}], max {relayOptions.MaxConcurrentFlows} flow(s), idle {relayOptions.IdleTimeout.TotalSeconds:F0}s. " +
            "QUIC is not implemented. Press Ctrl+C to stop.");
        if (relayOptions.AllowNonLoopbackListen && !IPAddress.IsLoopback(relayOptions.ListenEndPoint.Address))
            Console.Error.WriteLine(
                "warning: binding a non-loopback address exposes the relay beyond this host. " +
                "Ensure the upstream and access are intended.");

        var tcs = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };

        int interval = o.Int("stats-interval", 0);
        if (interval > 0)
        {
            while (!tcs.Task.IsCompleted)
            {
                await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(interval))).ConfigureAwait(false);
                Console.Error.WriteLine(FormatUdpRelayStats(relay.Snapshot()));
            }
        }
        else
        {
            await tcs.Task.ConfigureAwait(false);
        }

        Console.Error.WriteLine("UDP relay stopped. " + FormatUdpRelayStats(relay.Snapshot()));
        return 0;
    }

    private static string FormatUdpRelayStats(UdpRelayStatistics s) =>
        $"flows={s.FlowsOpened} active={s.ActiveFlows} rejected={s.FlowsRejected} bind-fail={s.UpstreamBindFailures} " +
        $"c->u={s.DatagramsClientToUpstream} dg/{s.BytesClientToUpstream} B u->c={s.DatagramsUpstreamToClient} dg/{s.BytesUpstreamToClient} B" +
        (s.PerNic.Count == 0 ? "" : " | " + string.Join(" | ",
            s.PerNic.Select(n => $"{n.NicName}: flows={n.Flows} up={n.BytesClientToUpstream} down={n.BytesUpstreamToClient}")));

    /// <summary>
    /// NIC selection for the UDP relay: builds candidate bindings for the upstream's address
    /// family and applies the same --nic / --nic-exact contract as the TCP data-path commands.
    /// --nic-exact resolves the adapter via the shared resolver, then binds it in the upstream
    /// family (so an IPv6 upstream pins to the adapter's IPv6 source). Returns the selected
    /// bindings and their link speeds, or an error for an exit-2 stop before any socket opens.
    /// </summary>
    private static (string? Error, IReadOnlyList<NicBinding>? Bindings, Dictionary<string, long> Speeds)
        SelectDatagramBindings(ArgMap o, IReadOnlyList<AdapterInfo> adapters, AddressFamily family)
    {
        var speeds = new Dictionary<string, long>();
        var candidates = new List<NicBinding>();
        foreach (AdapterInfo a in adapters.Where(a => a.IsCandidate))
        {
            NicBinding? b = NicBinding.FromAdapter(a, family);
            if (b is null) continue;
            candidates.Add(b);
            speeds[b.NicName] = a.Descriptor.SpeedBitsPerSecond;
        }

        string? nicFilter = o.Value("nic");
        string? nicExact = o.Value("nic-exact");

        if (o.Has("nic-exact") && string.IsNullOrWhiteSpace(nicExact))
            return ("--nic-exact requires a non-empty <name|id|ifIndex> value.", null, speeds);
        if (NicSelection.ValidateMutuallyExclusive(nicFilter, nicExact) is { } conflict)
            return (conflict, null, speeds);

        if (nicExact is not null)
        {
            NicExactResolution resolution = NicSelection.ResolveExact(adapters, nicExact);
            // ResolveExact validates the match count and candidacy; its IPv4 binding is only
            // reused directly for an IPv4 upstream. For IPv6 we rebind the resolved adapter.
            if (resolution.Outcome is not (NicExactOutcome.Found or NicExactOutcome.NoUsableAddress))
                return (DescribeNicExactFailure(nicExact, resolution), null, speeds);
            if (resolution.Adapter is not { } adapter)
                return (DescribeNicExactFailure(nicExact, resolution), null, speeds);

            NicBinding? binding = NicBinding.FromAdapter(adapter, family);
            if (binding is null)
                return ($"--nic-exact '{nicExact}' matched candidate '{adapter.Name}' but it has no usable " +
                        $"{(family == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4")} address to bind.", null, speeds);
            speeds[binding.NicName] = adapter.Descriptor.SpeedBitsPerSecond;
            return (null, new[] { binding }, speeds);
        }

        if (nicFilter is not null)
            return (null, NicSelection.ApplyPartialFilter(candidates, nicFilter), speeds);

        return (null, candidates, speeds);
    }

    /// <summary>
    /// Runs the loopback-only local SOCKS5 / HTTP CONNECT proxy (VELO-29, ADR 0010) for browsers
    /// and other proxy-aware apps. Accelerated destinations are opened NIC-pinned through the
    /// engine (connection-level distribution); excluded destinations (LAN, VPN/Tailscale routes,
    /// loopback, IPv6 without a binding, ...) go direct with normal Windows routing. Changes no
    /// Windows setting: a client uses the proxy only when explicitly configured to.
    /// </summary>
    private static async Task<int> CmdProxy(ArgMap o)
    {
        int port = o.Int("port", LocalProxyOptions.DefaultPort);

        var discovery = new AdapterDiscovery(new SystemNetworkAdapterSource(),
            new AdapterFilterOptions { IncludeWireless = o.Has("include-wireless") });
        IReadOnlyList<AdapterInfo> adapters = discovery.GetAll();

        var bindings = new List<NicBinding>();
        var speeds = new Dictionary<string, long>();
        foreach (var c in adapters.Where(a => a.IsCandidate))
        {
            var b = NicBinding.FromAdapterIPv4(c);
            if (b is null) continue;
            bindings.Add(b);
            speeds[b.NicName] = c.Descriptor.SpeedBitsPerSecond;
        }

        (string? nicError, NicExactResolution? resolution, IReadOnlyList<NicBinding>? selected) =
            SelectNicBindings(o, adapters, bindings);
        if (nicError is not null) return Fail(nicError);
        bindings = selected!.ToList();
        if (resolution is { Outcome: NicExactOutcome.Found, Binding: { } exactBinding, Adapter: { } exactAdapter })
            speeds[exactBinding.NicName] = exactAdapter.Descriptor.SpeedBitsPerSecond;
        if (bindings.Count == 0) return Fail("No candidate NICs with a usable IPv4 address were found.");

        List<IPNetwork> excludedNetworks;
        try
        {
            excludedNetworks = SplitList(o.Value("exclude")).Select(IPNetwork.Parse).ToList();
        }
        catch (Exception ex)
        {
            return Fail($"invalid --exclude CIDR: {ex.Message}");
        }
        List<string> excludedHosts = SplitList(o.Value("exclude-host")).ToList();

        LocalProxyOptions proxyOptions;
        try
        {
            proxyOptions = LocalProxyOptions.Create(
                new IPEndPoint(IPAddress.Loopback, port),
                maxConcurrentConnections: o.Int("max-connections", LocalProxyOptions.DefaultMaxConcurrentConnections),
                bufferSize: o.Int("buffer", LocalProxyOptions.DefaultBufferSize),
                idleTimeout: o.Has("idle-timeout") ? TimeSpan.FromSeconds(o.Int("idle-timeout", 0)) : TimeSpan.FromMinutes(5),
                fallbackToDirect: !o.Has("no-fallback"));
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }

        var engineOptions = new EngineOptions
        {
            Strategy = ParseStrategy(o.Value("strategy")),
            ConnectTimeout = TimeSpan.FromSeconds(o.Int("connect-timeout", 5)),
            MaxConnectAttempts = Math.Max(1, o.Int("attempts", bindings.Count)),
        };

        StreamWriter? log = null;
        if (o.Value("log") is { } logPath)
        {
            log = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        }
        var logLock = new object();
        var jsonOptions = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // readable non-ASCII NIC names
        };

        await using var engine = new ConnectionEngine(bindings, engineOptions, null, speeds);
        await using var proxy = new LocalProxyServer(proxyOptions, engine, listen => new DestinationPolicy(new DestinationPolicyOptions
        {
            Bindings = bindings,
            ProxyListenEndPoint = listen,
            AllowPrivateNetworksForTesting = o.Has("allow-lan-for-testing"),
            ExcludedNetworks = excludedNetworks,
            ExcludedHostSuffixes = excludedHosts,
            RouteInspector = new WindowsRouteInspector(),
        }));
        bool verbose = o.Has("verbose");
        proxy.ConnectionCompleted += r =>
        {
            if (log is not null)
                lock (logLock) log.WriteLine(System.Text.Json.JsonSerializer.Serialize(r, jsonOptions));
            if (verbose)
                Console.Error.WriteLine($"#{r.Id} {r.Protocol} {r.Host}:{r.Port} -> {r.Route}" +
                    $"{(r.Nic is null ? "" : " via " + r.Nic)} ({r.Reason}) up={r.BytesUp} down={r.BytesDown}" +
                    $"{(r.Error is null ? "" : " error=" + r.Error)}");
        };

        try
        {
            proxy.Start();
        }
        catch (SocketException ex)
        {
            log?.Dispose();
            return Fail($"cannot listen on {proxyOptions.ListenEndPoint}: {ex.Message}");
        }

        Console.Error.WriteLine(
            $"VELOCIX local proxy listening on {proxy.ListenEndPoint} (SOCKS5 + HTTP CONNECT) via {bindings.Count} NIC(s) " +
            $"[{string.Join(", ", bindings.Select(b => $"{b.NicName} {b.LocalAddress}"))}] strategy={engineOptions.Strategy}.");
        Console.Error.WriteLine(
            $"Configure a client explicitly, e.g. curl -x socks5h://{proxy.ListenEndPoint} ... or " +
            $"chrome --proxy-server=\"socks5://{proxy.ListenEndPoint}\". No Windows setting is changed. Ctrl+C to stop.");

        var tcs = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };

        int interval = o.Int("stats-interval", 0);
        if (interval > 0)
        {
            while (!tcs.Task.IsCompleted)
            {
                await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(interval))).ConfigureAwait(false);
                Console.Error.WriteLine(FormatProxyStats(proxy.Snapshot()));
            }
        }
        else
        {
            await tcs.Task.ConfigureAwait(false);
        }

        await proxy.DisposeAsync().ConfigureAwait(false);
        Console.Error.WriteLine("Proxy stopped. " + FormatProxyStats(proxy.Snapshot()));
        log?.Dispose();
        return 0;
    }

    private static IEnumerable<string> SplitList(string? value) =>
        (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string FormatProxyStats(LocalProxyStatistics s) =>
        $"accepted={s.Accepted} active={s.Active} accelerated={s.Accelerated} direct={s.Direct} " +
        $"fallback={s.FallbackToDirect} rejected={s.Rejected} failed={s.Failed} | " +
        string.Join(" | ", s.PerNic.Select(n => $"{n.NicName}: conns={n.Connections} active={n.Active} up={n.BytesUp} down={n.BytesDown}")) +
        $" | direct: up={s.DirectBytesUp} down={s.DirectBytesDown}";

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

    private static async Task<int> CmdSource(ArgMap o)
    {
        int port = o.Int("port", 5201);
        var address = o.Value("bind") is { } b ? IPAddress.Parse(b) : IPAddress.Any;
        int chunk = o.Int("buffer", 64 * 1024);
        if (chunk <= 0) return Fail("--buffer must be > 0.");
        await using var source = new TcpSource(address, port, chunk);
        source.Start();
        Console.Error.WriteLine($"TCP source streaming on {address}:{source.Port} (download peer for 'benchmark --direction down'). Press Ctrl+C to stop.");
        var tcs = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };
        await tcs.Task.ConfigureAwait(false);
        Console.Error.WriteLine($"Sent {source.BytesSent} bytes total.");
        return 0;
    }

    private static BenchmarkDirection ParseDirection(string? s) => s?.ToLowerInvariant() switch
    {
        null or "up" or "upload" or "send" or "tx" => BenchmarkDirection.Upload,
        "down" or "download" or "recv" or "receive" or "rx" => BenchmarkDirection.Download,
        _ => throw new ArgumentException($"Unknown --direction '{s}' (use up|down)."),
    };

    private static LoadBalancingStrategy ParseStrategy(string? s) => s?.ToLowerInvariant() switch
    {
        null or "roundrobin" or "rr" => LoadBalancingStrategy.RoundRobin,
        "weighted" or "wrr" => LoadBalancingStrategy.WeightedByLinkSpeed,
        "leastconn" or "lc" => LoadBalancingStrategy.LeastConnections,
        "adaptive" or "ad" => LoadBalancingStrategy.Adaptive,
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

    internal static void PrintBenchmarkTable(BenchmarkResult r, TextWriter? output = null)
    {
        output ??= Console.Out;
        output.WriteLine($"Host {r.Host}:{r.Port}  strategy={r.Strategy}  direction={r.Direction}  duration={r.DurationSeconds:F2}s");
        output.WriteLine($"Basis: {r.MeasurementBasis}");
        string mbCol = r.Direction == BenchmarkDirection.Download ? "MB recv" : "MB sent";
        string addressColumn = r.PerNic.Any(n => n.LocalAddress.Contains(':')) ? "IPv6" : "IPv4";
        int addressWidth = Math.Max(16, r.PerNic.Select(n => n.LocalAddress.Length).DefaultIfEmpty().Max());
        output.WriteLine($"{"NIC",-24} {addressColumn.PadRight(addressWidth)} {"ifIdx",6} {"conn",5} {"unicastIF",10} {mbCol,10} {"Mbps",10} {"Peak Mbps",10}  TCP retrans B (observed/established)  TCP RTT (ms, samples/established)");
        foreach (var n in r.PerNic)
        {
            output.WriteLine($"{Trim(n.NicName, 24),-24} {n.LocalAddress.PadRight(addressWidth)} {n.InterfaceIndex,6} " +
                              $"{n.ConnectionsEstablished,5} {(n.UnicastInterfaceApplied ? "yes" : "no"),10} " +
                              $"{n.TransferredBytes / 1_000_000.0,10:F1} {n.MbitsPerSecond,10:F1} {OrNotMeasured(n.PeakMbitsPerSecond, "F1"),10}  " +
                              RetransmissionCell(r.Direction, n.ObservedRetransmittedBytes, n.RetransmissionObservations, n.ConnectionsEstablished) + "  " +
                              RttCell(n.AverageTcpRtt, n.TcpRttSamples, n.ConnectionsEstablished));
            foreach (var e in n.Errors.Take(2)) output.WriteLine($"    ! {e}");
        }
        output.WriteLine($"{"TOTAL",-24} {new string(' ', addressWidth)} {"",6} {r.TotalConnectionsEstablished,5} {"",10} " +
                          $"{r.TotalTransferredBytes / 1_000_000.0,10:F1} {r.TotalMbitsPerSecond,10:F1} {OrNotMeasured(r.TotalPeakMbitsPerSecond, "F1"),10}  " +
                          RetransmissionCell(r.Direction, r.ObservedRetransmittedBytes, r.RetransmissionObservations, r.TotalConnectionsEstablished) + "  " +
                          RttCell(r.AverageTcpRtt, r.TcpRttSamples, r.TotalConnectionsEstablished));
        if (r.ProcessUsage is not { } u) return;
        // Whole-process values, hence below TOTAL and not in the NIC rows.
        output.WriteLine($"Process CPU: {OrNotMeasured(u.CpuTime?.TotalMilliseconds, "F0")} ms = " +
                         $"{OrNotMeasured(u.CpuPercentOfOneLogicalProcessor, "F1")}% of one logical processor, " +
                         $"{OrNotMeasured(u.CpuPercentOfAllLogicalProcessors, "F1")}% of all {OrNotMeasured(u.LogicalProcessorCount, "D")}");
        output.WriteLine($"Process working set: before={OrNotMeasured(u.WorkingSetStartBytes / 1_000_000.0, "F1")} MB " +
                         $"after={OrNotMeasured(u.WorkingSetEndBytes / 1_000_000.0, "F1")} MB");
        foreach (string e in u.Errors) output.WriteLine($"    ! process: {e}");
    }

    private static string RetransmissionCell(BenchmarkDirection direction, long? bytes, int observed, int established)
    {
        if (direction == BenchmarkDirection.Download) return "not applicable";
        string coverage = $"({observed}/{established})";
        if (bytes is null) return $"unavailable {coverage}";
        return observed < established ? $"{bytes} subtotal {coverage}" : $"{bytes} {coverage}";
    }

    /// <summary>
    /// VELO-256: the OS-measured connection RTT with its sample coverage, e.g. "1.23 ms (14/16)".
    /// The average covers only the sampled connections — the count next to it says how many, so a
    /// partial sample is not mistaken for full coverage. An OS that cannot report RTT (or nothing
    /// measurable) reads "not measured", never 0. This is the TCP stack's own estimate, not the
    /// connect latency the client times itself.
    /// </summary>
    private static string RttCell(TimeSpan? average, int samples, int established)
    {
        string coverage = $"({samples}/{established})";
        return average is { } rtt
            ? $"{rtt.TotalMilliseconds:F2} ms {coverage}"
            : $"not measured {coverage}";
    }

    internal static void PrintEngineStats(EngineStatistics r, double seconds, IReadOnlyList<string> sendErrors, TextWriter? output = null)
    {
        output ??= Console.Out;
        output.WriteLine($"Connections: total={r.TotalConnections} open={r.Established} closed={r.Closed} " +
                          $"failed={r.Failed} cancelled={r.Cancelled}");
        output.WriteLine($"Transferred in {seconds:F2}s: sent={r.TotalBytesSent / 1_000_000.0:F1} MB " +
                          $"received={r.TotalBytesReceived / 1_000_000.0:F1} MB (application-level bytes)");
        if (r.AverageConnectLatency is { } avg)
            output.WriteLine($"Connect latency: avg={avg.TotalMilliseconds:F1} ms " +
                              $"max={(r.MaxConnectLatency?.TotalMilliseconds ?? 0):F1} ms");
        // RTT is the OS-measured TCP round trip, separate from the connect latency above.
        output.WriteLine(r.AverageTcpRtt is { } rtt
            ? $"TCP RTT (TCP_INFO): avg={rtt.TotalMilliseconds:F2} ms over {r.TcpRttSamples} connection(s)"
            : "TCP RTT (TCP_INFO): not measured");
        output.WriteLine($"{"NIC",-24} {"IPv4",-16} {"ifIdx",6} {"open",5} {"closed",7} {"failed",7} " +
                          $"{"attempts",9} {"MB sent",9} {"MB recv",9} {"avgLat(ms)",11} {"tcpRtt(ms)",11}");
        foreach (var n in r.PerNic)
        {
            output.WriteLine($"{Trim(n.NicName, 24),-24} {n.LocalAddress,-16} {n.InterfaceIndex,6} " +
                              $"{n.ConnectionsEstablished,5} {n.ConnectionsClosed,7} {n.ConnectionsFailed,7} " +
                              $"{n.ConnectAttempts,9} {n.BytesSent / 1_000_000.0,9:F1} {n.BytesReceived / 1_000_000.0,9:F1} " +
                              $"{MsOrNotMeasured(n.AverageConnectLatency, "F1"),11} {MsOrNotMeasured(n.AverageTcpRtt, "F2"),11}");
        }
        foreach (ConnectionFailureInfo f in r.Failures.Take(5))
            output.WriteLine($"    ! conn #{f.ConnectionId} [{f.NicName}]: {f.Reason}");
        foreach (string e in sendErrors.Take(5))
            output.WriteLine($"    ! send: {e}");
    }

    /// <summary>"n/a" for a missing value: a printed 0 would read as a measurement.</summary>
    private static string MsOrNotMeasured(TimeSpan? value, string format) =>
        OrNotMeasured(value?.TotalMilliseconds, format);

    private static string OrNotMeasured<T>(T? value, string format) where T : struct, IFormattable =>
        value?.ToString(format, null) ?? "n/a";

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static int Fail(string msg, TextWriter? error = null) { (error ?? Console.Error).WriteLine($"error: {msg}"); return 2; }

    private static int PrintUsageAnd(int code) { PrintUsage(); return code; }

    private static void PrintUsage()
    {
        Console.WriteLine(
@"MultiLAN Accelerator CLI (Phase 1 + Phase 2 connection engine)

Usage:
  multilan --help | multilan <command> --help   (or -h)
      Show this help and exit without running the command.

  multilan list [--all] [--json|--csv] [--include-down] [--include-wireless]
      List detected adapters. Default shows only physical candidates.

  multilan benchmark --host <ip|name> [--ipv6] [--port N] [--connections N] [--duration S]
                     [--direction up|down|both] [--source-port N]
                     [--strategy rr|weighted|leastconn] [--nic <substr>]
                     [--nic-exact <name|id|ifIndex>]
                     [--buffer BYTES] [--include-wireless] [--json|--csv]
      Open N TCP connections distributed across candidate NICs and measure
      per-NIC application-level throughput. IPv4 is the default. Use --ipv6
      with an IPv6 literal (e.g. ::1) or a hostname with an IPv6 address.
      Both the destination and the NIC source addresses use the selected family.
      --direction up (default) streams to
      the remote and counts bytes sent (requires a draining TCP sink: 'sink'
      below, or an iperf3 server). --direction down reads bytes streamed by the
      remote and counts bytes received (requires a 'source' peer below, or an
      iperf3 reverse-mode server, iperf3 -R). Use --duration or a large enough
      transfer so connect/ramp overhead does not dominate the reported rate.
      --duration must be from 1 to 4294967 seconds (the .NET timer maximum);
      out-of-range values are rejected before any discovery or connection work.
      For simultaneous upload and download, start sink and source on distinct
      ports of the same host. Use --direction both --port <sink> --source-port
      <source>. Connections are per direction. Both reports share one interval
      and process sample. JSON contains two reports, CSV one TOTAL per direction.
      Peak Mbps samples completed application bytes every 250 ms using actual
      elapsed time (1 Mbps = 1,000,000 bits/s). Short final intervals are omitted.
      TOTAL peaks use all NICs in the same interval, separately per direction.
      Without a full interval containing an established connection, the peak is
      n/a in the table, null in JSON and empty in CSV.
      Also reports this process's CPU time over the run (as a percentage of one
      logical processor and of all of them) and its working set before/after.
      These are process-wide: CSV carries them on the TOTAL row only, and a value
      that could not be read is null (JSON) / empty (CSV) / n/a, never 0.
      Upload TCP retransmission bytes sum final local sender counters on observed
      connections. Compare observations with established connections for coverage.
      Missing bytes are null in JSON and empty in CSV. Download is outside scope.

  multilan transfer --host <ip|name> [--port N] [--connections N] [--bytes N]
                    [--strategy rr|weighted|leastconn|adaptive] [--nic <substr>]
                    [--nic-exact <name|id|ifIndex>]
                    [--connect-timeout S] [--attempts N] [--op-timeout S]
                    [--proxy http|socks5 --proxy-host <ip|name> --proxy-port N]
                    [--proxy-max-handshake BYTES]
                    [--include-wireless] [--json|--csv]
      Send --bytes per connection over N connections opened through the Phase 2
      connection engine (NIC-pinned, with connect retries on other NICs), then
      report structured engine statistics: per-NIC bytes, failures and connect
      latency. Requires a reachable TCP sink (see 'sink', or an iperf3 server).
      With --proxy, each connection is tunnelled through the given HTTP CONNECT
      or SOCKS5 (no-auth) forward proxy over the pinned NIC; the default is a
      direct connection.

  multilan relay --listen-port N --upstream-host <ip|name> --upstream-port N
                 [--listen-host <ip>] [--max-connections N] [--buffer BYTES]
                 [--connect-timeout S] [--idle-timeout S] [--attempts N]
                 [--strategy rr|weighted|leastconn|adaptive] [--nic <substr>]
                 [--nic-exact <name|id|ifIndex>] [--include-wireless]
                 [--allow-nonloopback]
      Accept local TCP connections and forward each one to the upstream endpoint
      through the Phase 2 NIC-pinned connection engine (bidirectional relay with
      per-connection cancellation, idle timeout and bounded concurrency). The
      listen address is loopback-only unless --allow-nonloopback is given; no
      authentication, TLS termination, WFP or routing changes are performed.
      Runs until Ctrl+C.

  multilan relay-udp --listen-port N --upstream-host <ip|name> --upstream-port N
                     [--listen-host <ip>] [--listen6] [--max-flows N] [--buffer BYTES]
                     [--idle-timeout S] [--strategy rr|weighted|leastconn|adaptive]
                     [--nic <substr>] [--nic-exact <name|id|ifIndex>] [--include-wireless]
                     [--allow-nonloopback] [--stats-interval S]
      Receive UDP datagrams on a loopback-by-default endpoint and relay each distinct
      client flow (one source endpoint) to the single explicit upstream endpoint over a
      NIC-pinned UDP socket, distributing flows across candidate NICs per --strategy. A
      flow is pinned to one NIC for its whole life and is never split or migrated; an
      idle flow (no traffic either way for --idle-timeout, default 30s) is torn down.
      The upstream address family (IPv4/IPv6) selects the NIC binding family; the listen
      side is independent (--listen6 for an IPv6 loopback listener). The listen address is
      loopback-only unless --allow-nonloopback. No reliability, ordering, encryption, QUIC,
      WFP, driver, admin or Windows network configuration change is involved; only datagrams
      sent to the listen endpoint are touched. Runs until Ctrl+C.

  multilan proxy [--port N] [--strategy rr|weighted|leastconn|adaptive]
                 [--nic <substr>] [--nic-exact <name|id|ifIndex>] [--include-wireless]
                 [--exclude <cidr,cidr...>] [--exclude-host <suffix,suffix...>]
                 [--allow-lan-for-testing]
                 [--max-connections N] [--buffer BYTES] [--connect-timeout S]
                 [--attempts N] [--idle-timeout S] [--no-fallback]
                 [--log <path.jsonl>] [--stats-interval S] [--verbose]
      Run the loopback-only local proxy (SOCKS5 + HTTP CONNECT/plain HTTP on one
      port, default 18080) for browsers, curl and download tools. Each new TCP
      connection to an Internet destination is pinned to one physical NIC and
      distributed across NICs; LAN / loopback / CGNAT-Tailscale / link-local /
      multicast destinations, destinations whose Windows route is not a bound
      physical NIC (VPN, Tailscale exit node) and IPv6 (no IPv6 binding) go
      direct via normal Windows routing. Use --allow-lan-for-testing only for a
      controlled LAN throughput test; it is not a normal acceleration setting.
      TLS is relayed opaquely (never
      decrypted). No Windows proxy/route/DNS setting is changed; clients use the
      proxy only when explicitly configured. --log writes one JSON line per
      connection (host, port, route, NIC, bytes; never payload). Ctrl+C to stop.

  multilan sink [--port N] [--bind <ip>]
      Run a local TCP sink that drains received bytes (upload-direction peer for
      'benchmark'/'transfer' loopback/LAN tests).

  multilan source [--port N] [--bind <ip>] [--buffer BYTES]
      Run a local TCP source that streams bytes to each client until it
      disconnects (download-direction peer for 'benchmark --direction down').

Notes:
  * NIC selection (transfer / benchmark):
      --nic <substr>       legacy case-insensitive SUBSTRING filter on the NIC
                           name (kept for backward compatibility; may match
                           several adapters, e.g. 'Ethernet' matches 'Ethernet 2').
      --nic-exact <name|id|ifIndex>
                           selects EXACTLY ONE adapter. The specifier is matched
                           by exact string equality (no substring, no trimming,
                           case-insensitive) against the NIC name, the adapter Id
                           (GUID on Windows), or — for a plain decimal integer —
                           the IPv4InterfaceIndex shown by 'multilan list --json'
                           (IPv6InterfaceIndex for benchmark --ipv6; 0 never
                           matches). The two flags
                           are mutually exclusive.
  * --nic-exact is validated BEFORE any traffic: if the specifier does not
    resolve to exactly one usable candidate (no match, ambiguous match, non-
    candidate adapter, or candidate without an address in the selected family), the command stops
    with a distinct error and exit code 2.
  * --strategy adaptive (transfer / relay) selects each NEW connection's NIC from a
    smoothed, hysteresis-damped score over live per-NIC observations (link speed,
    active load, connect success/latency, recent throughput). Established connections
    are never migrated. It needs the engine's runtime feedback, so the static
    'benchmark' command rejects 'adaptive' (use transfer/relay instead).
  * Throughput reported is application-level. Real-machine acceptance requires
    NIC-counter (Get-NetAdapterStatistics) / pktmon verification on Windows 11.");
    }
}

/// <summary>Tiny flag parser: --key value, or --flag (boolean).</summary>
internal sealed class ArgMap
{
    private readonly Dictionary<string, string?> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _keysWithBlankValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string?>> _allValues = new(StringComparer.OrdinalIgnoreCase);

    public ArgMap(string[] args, string command)
    {
        // Validate each occurrence before dispatch, including options consumed after DNS or bind.
        string[] intOptions = command switch
        {
            "benchmark" => ["port", "source-port", "connections", "duration", "buffer"],
            "transfer" => ["port", "connections", "connect-timeout", "attempts", "op-timeout", "proxy-port", "proxy-max-handshake"],
            "relay" => ["listen-port", "upstream-port", "max-connections", "buffer", "connect-timeout", "idle-timeout", "attempts"],
            "relay-udp" => ["listen-port", "upstream-port", "max-flows", "buffer", "idle-timeout", "stats-interval"],
            "proxy" => ["port", "max-connections", "buffer", "idle-timeout", "connect-timeout", "attempts", "stats-interval"],
            "sink" => ["port"],
            "source" => ["port", "buffer"],
            _ => [],
        };
        // Options that only accept their value as a separate argument ('--option value'). The
        // '=' form would store the whole 'option=value' token as one key, leaving Value("option")
        // unset and silently falling through to the default, so reject it like the integer
        // options above (VELO-285). --nic/--nic-exact join them (VELO-287): an equals-form NIC
        // spec would silently skip selection and start traffic on unselected adapters.
        // sink/source --bind joins them too (VELO-288): `--bind=127.0.0.1` left Value("bind")
        // unset and the listener silently bound IPAddress.Any instead of the given address.
        string[] separateValueOptions = command switch
        {
            "benchmark" => ["direction", "strategy", "nic", "nic-exact"],
            "transfer" or "relay" or "relay-udp" or "proxy" => ["strategy", "nic", "nic-exact"],
            "sink" or "source" => ["bind"],
            _ => [],
        };
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            string key = args[i][2..];
            int equalsIndex = key.IndexOf('=');
            string option = equalsIndex < 0 ? key : key[..equalsIndex];
            bool isInt = intOptions.Contains(option, StringComparer.OrdinalIgnoreCase);
            bool isLong = command == "transfer" && option.Equals("bytes", StringComparison.OrdinalIgnoreCase);
            if (equalsIndex >= 0 && (isInt || isLong))
                throw new ArgumentException($"--{option} requires a separate integer argument.");
            if (equalsIndex >= 0 && separateValueOptions.Contains(option, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"--{option} requires a separate value argument.");

            string? value = null;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                value = args[++i];
            _map[key] = value;
            if (!_allValues.TryGetValue(key, out var values)) _allValues[key] = values = [];
            values.Add(value);
            if (string.IsNullOrWhiteSpace(value))
                _keysWithBlankValues.Add(key);
            if (isInt) Int(key, 0);
            if (isLong) Long(key, 0);
        }
    }

    public bool Has(string key) => _map.ContainsKey(key);
    public bool HasBlankValue(string key) => _keysWithBlankValues.Contains(key);
    public string? Value(string key) => _map.TryGetValue(key, out var v) ? v : null;
    /// <summary>Every value seen for <paramref name="key"/> in argument order (last-wins for <see cref="Value"/>).</summary>
    public IReadOnlyList<string?> Values(string key) => _allValues.TryGetValue(key, out var v) ? v : [];
    public int Int(string key, int dflt) => Number(key, dflt);
    public long Long(string key, long dflt) => Number(key, dflt);

    private T Number<T>(string key, T dflt) where T : struct, IParsable<T>
    {
        if (!_map.TryGetValue(key, out var value)) return dflt;
        if (T.TryParse(value, null, out T number)) return number;
        throw new ArgumentException($"--{key} requires an integer in the {typeof(T).Name} range.");
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Net;

namespace MultiLAN.Core.Benchmark;

/// <summary>
/// Opens a set of TCP connections distributed across the given NIC bindings and streams
/// data to the target for a fixed duration, recording per-NIC application-level transfer.
/// This is the Phase 1 "single NIC vs. multiple NICs" comparison harness.
/// </summary>
public sealed class MultiNicBenchmark
{
    private readonly NicBoundConnector _connector;

    public MultiNicBenchmark(NicBoundConnector? connector = null)
        => _connector = connector ?? new NicBoundConnector();

    public async Task<BenchmarkResult> RunAsync(
        IReadOnlyList<NicBinding> nics, BenchmarkOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nics);
        ArgumentNullException.ThrowIfNull(options);
        if (nics.Count == 0) throw new ArgumentException("At least one NIC binding required.", nameof(nics));

        var speeds = new Dictionary<string, long>();
        var planner = new ConnectionPlanner(nics, speeds);
        IReadOnlyList<NicBinding> plan = planner.Plan(options.ConnectionCount, options.Strategy);

        IPAddress remoteAddr = await ResolveAsync(options.Host, cancellationToken).ConfigureAwait(false);
        var remote = new IPEndPoint(remoteAddr, options.Port);

        var sentByNic = new ConcurrentDictionary<string, long>();
        var establishedByNic = new ConcurrentDictionary<string, int>();
        var unicastByNic = new ConcurrentDictionary<string, bool>();
        var errorsByNic = new ConcurrentDictionary<string, ConcurrentQueue<string>>();

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        runCts.CancelAfter(TimeSpan.FromSeconds(options.DurationSeconds));
        var deadlineToken = runCts.Token;

        var payload = new byte[options.BufferSizeBytes];
        Random.Shared.NextBytes(payload);

        var sw = Stopwatch.StartNew();
        var tasks = plan.Select(binding => Task.Run(async () =>
        {
            var errQueue = errorsByNic.GetOrAdd(binding.NicName, _ => new ConcurrentQueue<string>());
            try
            {
                using NicBoundConnection conn = await _connector
                    .ConnectAsync(binding, remote, options.ConnectTimeout, cancellationToken)
                    .ConfigureAwait(false);

                establishedByNic.AddOrUpdate(binding.NicName, 1, (_, v) => v + 1);
                unicastByNic[binding.NicName] = conn.UnicastInterfaceApplied;

                long sent = 0;
                try
                {
                    while (!deadlineToken.IsCancellationRequested)
                    {
                        int n = await conn.Socket.SendAsync(payload, SocketFlags.None, deadlineToken).ConfigureAwait(false);
                        if (n <= 0) break;
                        sent += n;
                    }
                }
                finally
                {
                    // The duration deadline usually cancels an in-flight send; record the
                    // bytes transferred so far instead of losing the whole accounting
                    // (fix: otherwise a deadline-hit send discarded the connection's stats).
                    sentByNic.AddOrUpdate(binding.NicName, sent, (_, v) => v + sent);
                }
            }
            catch (OperationCanceledException) { /* duration elapsed */ }
            catch (Exception ex)
            {
                errQueue.Enqueue(ex.GetType().Name + ": " + ex.Message);
            }
        }, cancellationToken)).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        sw.Stop();
        double elapsed = sw.Elapsed.TotalSeconds;

        var perNic = nics.Select(n =>
        {
            var errs = errorsByNic.TryGetValue(n.NicName, out var q) ? q.ToArray() : Array.Empty<string>();
            return new NicBenchmarkResult
            {
                NicName = n.NicName,
                LocalAddress = n.LocalAddress.ToString(),
                InterfaceIndex = n.InterfaceIndex,
                ConnectionsPlanned = plan.Count(p => p.NicName == n.NicName),
                ConnectionsEstablished = establishedByNic.TryGetValue(n.NicName, out int c) ? c : 0,
                UnicastInterfaceApplied = unicastByNic.TryGetValue(n.NicName, out bool u) && u,
                BytesSent = sentByNic.TryGetValue(n.NicName, out long b) ? b : 0,
                Seconds = elapsed,
                Errors = errs,
            };
        }).ToList();

        return new BenchmarkResult
        {
            StartedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-elapsed),
            DurationSeconds = elapsed,
            Host = options.Host,
            Port = options.Port,
            Strategy = options.Strategy.ToString(),
            PerNic = perNic,
        };
    }

    private static async Task<IPAddress> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip)) return ip;
        IPAddress[] addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
               ?? addrs.First();
    }
}

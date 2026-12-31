using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Net;

namespace MultiLAN.Core.Benchmark;

/// <summary>
/// Opens a set of TCP connections distributed across the given NIC bindings and transfers
/// data to or from the target for a fixed duration, recording per-NIC application-level
/// transfer. This is the Phase 1 "single NIC vs. multiple NICs" comparison harness.
///
/// Direction (<see cref="BenchmarkOptions.Direction"/>): <c>Upload</c> streams a payload to
/// the remote and counts bytes written (requires a draining <c>sink</c>/iperf3 server);
/// <c>Download</c> reads bytes streamed by the remote and counts bytes received (requires a
/// <c>source</c> peer or an iperf3 reverse-mode server). Both share the same NIC-pinning,
/// multi-NIC distribution, cancellation and deadline semantics.
///
/// Semantics: <see cref="BenchmarkOptions.DurationSeconds"/> bounds the whole run —
/// connect establishment as well as the transfer — so the reported duration cannot be
/// exceeded by a hanging connect. Reaching the deadline is a normal partial result;
/// cancellation of the caller's token instead propagates as <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class MultiNicBenchmark
{
    private readonly INicBoundConnector _connector;
    private readonly IProcessResourceProbe _resourceProbe;
    private readonly Func<Socket, uint?> _sampleRetransmittedBytes;
    private readonly ISocketTransfer _socketIo;
    private readonly TimeProvider _deadlineTimeProvider;
    private readonly ITcpRttSampler _rttSampler;

    public MultiNicBenchmark(INicBoundConnector? connector = null)
        : this(connector, new CurrentProcessResourceProbe())
    {
    }

    internal MultiNicBenchmark(INicBoundConnector? connector, IProcessResourceProbe resourceProbe,
        Func<Socket, uint?>? sampleRetransmittedBytes = null, ISocketTransfer? socketIo = null,
        TimeProvider? deadlineTimeProvider = null, ITcpRttSampler? rttSampler = null)
    {
        _connector = connector ?? new NicBoundConnector();
        _resourceProbe = resourceProbe;
        _socketIo = socketIo ?? new SocketTransfer();
        _deadlineTimeProvider = deadlineTimeProvider ?? TimeProvider.System;
        _sampleRetransmittedBytes = sampleRetransmittedBytes ?? new TcpInfoRetransmissionSampler().TrySample;
        _rttSampler = rttSampler ?? new TcpInfoRttSampler();
    }

    public async Task<BenchmarkResult> RunAsync(
        IReadOnlyList<NicBinding> nics, BenchmarkOptions options, CancellationToken cancellationToken = default)
    {
        var results = await RunDirectionsAsync(nics, options, null, cancellationToken).ConfigureAwait(false);
        return results[0];
    }

    /// <summary>Upload to Port and download from sourcePort using one deadline and clock.</summary>
    public Task<IReadOnlyList<BenchmarkResult>> RunBidirectionalAsync(
        IReadOnlyList<NicBinding> nics, BenchmarkOptions options, int sourcePort, CancellationToken cancellationToken = default)
        => RunDirectionsAsync(nics, options, sourcePort, cancellationToken);

    private async Task<IReadOnlyList<BenchmarkResult>> RunDirectionsAsync(
        IReadOnlyList<NicBinding> nics, BenchmarkOptions options, int? sourcePort, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nics);
        ArgumentNullException.ThrowIfNull(options);
        if (nics.Count == 0) throw new ArgumentException("At least one NIC binding required.", nameof(nics));

        AddressFamily family = nics[0].Family;
        if (nics.Any(nic => nic.Family != family || nic.LocalAddress.IsIPv4MappedToIPv6))
            throw new ArgumentException("Benchmark NIC bindings must use one IP address family.", nameof(nics));

        // VELO-290: reject durations the .NET deadline timer cannot represent before ANY
        // preparation work runs — otherwise the ArgumentOutOfRangeException from the
        // CancellationTokenSource(TimeSpan, ...) construction below (duration beyond
        // BenchmarkOptions.MaxDurationSeconds, or negative) surfaces only after planning,
        // DNS resolution, payload allocation, and resource observation have all executed.
        // This throws synchronously, before the first await, so direct Core callers get an
        // already-faulted task and no connection is ever attempted. Zero stays allowed
        // (TimeSpan.Zero is settable and fires the deadline immediately).
        if (options.DurationSeconds < 0 || options.DurationSeconds > BenchmarkOptions.MaxDurationSeconds)
            throw new ArgumentOutOfRangeException(nameof(options.DurationSeconds), options.DurationSeconds,
                $"Duration must be between 0 and {BenchmarkOptions.MaxDurationSeconds} seconds.");

        var planner = ConnectionPlanner.ForBindings(nics, options.LinkSpeeds);
        IReadOnlyList<NicBinding> plan = planner.Plan(options.ConnectionCount, options.Strategy);

        IPAddress remoteAddr = await ResolveAsync(options.Host, family, cancellationToken).ConfigureAwait(false);
        var directions = sourcePort is int port
            ? new[] { new DirectionRun(BenchmarkDirection.Upload, remoteAddr, options.Port, plan),
                      new DirectionRun(BenchmarkDirection.Download, remoteAddr, port, plan) }
            : new[] { new DirectionRun(options.Direction, remoteAddr, options.Port, plan) };

        // Upload uses a single shared, read-only payload across all connections; download
        // allocates a per-connection read buffer inside each task instead.
        var payload = directions.Any(run => run.Direction == BenchmarkDirection.Upload)
            ? new byte[options.BufferSizeBytes]
            : Array.Empty<byte>();
        if (payload.Length > 0) Random.Shared.NextBytes(payload);

        var resources = ProcessResourceObserver.Start(_resourceProbe);
        // Arm the deadline only after the setup above: a slow observation must not use up the
        // measurement window before any connection task starts.
        using var durationCts = new CancellationTokenSource(
            TimeSpan.FromSeconds(options.DurationSeconds), _deadlineTimeProvider);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, durationCts.Token);
        var deadlineToken = runCts.Token;
        var sw = Stopwatch.StartNew();
        var tasks = directions.SelectMany(run => run.Connections.Select(counter => Task.Run(async () =>
        {
            var binding = counter.Binding;
            var errQueue = run.ErrorsByNic.GetOrAdd(binding.NicName, _ => new ConcurrentQueue<string>());
            try
            {
                // The deadline token caps connect establishment as well, so a peer that
                // never accepts cannot keep the run alive past the measurement window.
                using NicBoundConnection conn = await _connector
                    .ConnectAsync(binding, run.Remote, options.ConnectTimeout, deadlineToken)
                    .ConfigureAwait(false);

                counter.Publish(0);
                long transferred = 0;
                run.EstablishedByNic.AddOrUpdate(binding.NicName, 1, (_, v) => v + 1);
                // One connection without the setting makes the NIC's flag false, whatever the order.
                bool applied = conn.UnicastInterfaceApplied;
                run.UnicastByNic.AddOrUpdate(binding.NicName, applied, (_, all) => all && applied);

                try
                {
                    if (run.Direction == BenchmarkDirection.Download)
                    {
                        // Download: read bytes streamed by the remote 'source' and count them.
                        // Each connection needs its own read buffer (unlike the shared, read-only
                        // upload payload) because the reads run concurrently.
                        var recvBuffer = new byte[options.BufferSizeBytes];
                        while (!deadlineToken.IsCancellationRequested)
                        {
                            int n = await _socketIo.ReceiveAsync(conn.Socket, recvBuffer, deadlineToken).ConfigureAwait(false);
                            if (n == 0)
                            {
                                if (sourcePort.HasValue && !deadlineToken.IsCancellationRequested)
                                    throw new IOException("Source closed before the deadline.");
                                break;
                            }
                            counter.Publish(transferred += n);
                        }
                    }
                    else
                    {
                        try
                        {
                            while (!deadlineToken.IsCancellationRequested)
                            {
                                int n = await _socketIo.SendAsync(conn.Socket, payload, deadlineToken).ConfigureAwait(false);
                                if (n <= 0) break;
                                counter.Publish(transferred += n);
                            }
                        }
                        finally
                        {
                            if (_sampleRetransmittedBytes(conn.Socket) is uint bytes)
                                run.RetransmissionsByNic.AddOrUpdate(binding.NicName, (bytes, 1),
                                    (_, previous) => (previous.Bytes + bytes, previous.Count + 1));
                        }
                    }
                }
                finally
                {
                    // VELO-256: sample the OS-measured RTT while the socket is still established,
                    // i.e. before the 'using' above disposes it when the connection task ends —
                    // in both directions, since each direction owns separate connections.
                    // Observability only: a sampler failure (or an unsupported OS) must never
                    // affect the transfer path, so the connection just contributes no RTT sample.
                    try
                    {
                        if (_rttSampler.TrySample(conn.Socket) is { } rtt && rtt > TimeSpan.Zero)
                            run.RttByNic.AddOrUpdate(binding.NicName, (rtt.Ticks, 1),
                                (_, previous) => (previous.Ticks + rtt.Ticks, previous.Count + 1));
                    }
                    catch (Exception)
                    {
                        // Fail open, same contract as the engine's RTT sampling (VELO-102).
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // Caller cancellation is not a completed measurement: propagate it.
            }
            catch (OperationCanceledException) when (deadlineToken.IsCancellationRequested)
            {
                // Duration deadline reached: normal partial result, already accounted. A connect
                // timeout is an OperationCanceledException too, but one raised before the deadline;
                // the handler below records it as a failure.
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.OperationAborted
                                             && deadlineToken.IsCancellationRequested)
            {
                // VELO-169: when this run's own cancellation (the duration deadline, or a
                // bidirectional teardown after a sibling failure) aborts an in-flight socket
                // operation, the Windows runtime can surface the abort as a raw Winsock 995
                // (OperationAborted) instead of the OperationCanceledException the catch above
                // handles — observed once on a Windows integration run. The bytes transferred
                // before the abort are already published by the connection counter, so this is the
                // same normal partial result. Deliberately narrow:
                //  - only OperationAborted (995): SocketError.Interrupted (WSAEINTR) is not
                //    produced by this async path (nothing calls WSACancelBlockingCall), so it
                //    stays an error;
                //  - only with this run's own cancellation behind it: a 995 raised before any
                //    cancellation is a real transfer failure and keeps the error handling below;
                //  - caller cancellation is unaffected: the ThrowIfCancellationRequested after
                //    Task.WhenAll still propagates it even if the abort leaked through here.
            }
            catch (Exception ex)
            {
                errQueue.Enqueue(ex.GetType().Name + ": " + ex.Message);
                if (sourcePort.HasValue) runCts.Cancel();
            }
        }, cancellationToken))).ToList();

        Task transfers = Task.WhenAll(tasks);
        do
        {
            await Task.WhenAny(transfers, Task.Delay(IntervalPeaks.Interval)).ConfigureAwait(false);
            TimeSpan timestamp = sw.Elapsed;
            foreach (var run in directions)
                run.Peaks.Observe(timestamp, run.Snapshot());
        } while (!transfers.IsCompleted);
        await transfers.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        sw.Stop();
        DateTimeOffset endedAtUtc = DateTimeOffset.UtcNow;
        double elapsed = sw.Elapsed.TotalSeconds;
        ProcessResourceUsage processUsage = resources.Stop(elapsed);

        return directions.Select(run =>
        {
            var bytes = run.Snapshot().ToDictionary(s => s.Name, s => s.Bytes.GetValueOrDefault());
            var perNic = nics.Select(n =>
            {
                var errs = run.ErrorsByNic.TryGetValue(n.NicName, out var q) ? q.ToArray() : Array.Empty<string>();
                // One entry per failed connection; count before the NIC-level note below is added.
                int failed = errs.Length;
                int planned = plan.Count(p => p == n);
                if (sourcePort.HasValue && run.EstablishedByNic.IsEmpty && planned > 0 && errs.Length == 0)
                    errs = new[] { "No connection established before the measurement ended." };
                run.RetransmissionsByNic.TryGetValue(n.NicName, out var observed);
                run.RttByNic.TryGetValue(n.NicName, out var rtt);
                return new NicBenchmarkResult
                {
                    NicName = n.NicName,
                    LocalAddress = n.LocalAddress.ToString(),
                    InterfaceIndex = n.InterfaceIndex,
                    ConnectionsPlanned = planned,
                    ConnectionsEstablished = run.EstablishedByNic.TryGetValue(n.NicName, out int c) ? c : 0,
                    ConnectionsFailed = failed,
                    UnicastInterfaceApplied = run.UnicastByNic.TryGetValue(n.NicName, out bool u) && u,
                    BytesSent = run.Direction == BenchmarkDirection.Upload ? bytes.GetValueOrDefault(n.NicName) : 0,
                    BytesReceived = run.Direction == BenchmarkDirection.Download ? bytes.GetValueOrDefault(n.NicName) : 0,
                    PeakMbitsPerSecond = run.Peaks.ForNic(n.NicName),
                    Direction = run.Direction,
                    ObservedRetransmittedBytes = observed.Count > 0 ? observed.Bytes : null,
                    RetransmissionObservations = observed.Count,
                    // VELO-256: average only over the connections that yielded a sample; the
                    // count says how many, so coverage is readable against ConnectionsEstablished.
                    AverageTcpRtt = rtt.Count > 0 ? TimeSpan.FromTicks(rtt.Ticks / rtt.Count) : null,
                    TcpRttSamples = rtt.Count,
                    Seconds = elapsed,
                    Errors = errs,
                };
            }).ToList();

            return new BenchmarkResult
            {
                StartedAtUtc = endedAtUtc.AddSeconds(-elapsed),
                DurationSeconds = elapsed,
                Host = options.Host,
                Port = run.Remote.Port,
                Strategy = options.Strategy.ToString(),
                Direction = run.Direction,
                PerNic = perNic,
                TotalPeakMbitsPerSecond = run.Peaks.Total,
                ProcessUsage = processUsage,
            };
        }).ToArray();
    }

    private sealed class ConnectionCounter(NicBinding binding)
    {
        private long _bytes = -1;
        public NicBinding Binding { get; } = binding;
        public long Bytes => Volatile.Read(ref _bytes);
        public void Publish(long bytes) => Volatile.Write(ref _bytes, bytes);
    }

    private sealed class DirectionRun(BenchmarkDirection direction, IPAddress address, int port, IReadOnlyList<NicBinding> plan)
    {
        public BenchmarkDirection Direction { get; } = direction;
        public IPEndPoint Remote { get; } = new(address, port);
        public ConcurrentDictionary<string, (long Bytes, int Count)> RetransmissionsByNic { get; } = new();
        // VELO-256: accumulated RTT ticks and sample count per NIC, from connections that were
        // still established when their transfer ended (sampled before socket disposal).
        public ConcurrentDictionary<string, (long Ticks, int Count)> RttByNic { get; } = new();
        public ConnectionCounter[] Connections { get; } = plan.Select(n => new ConnectionCounter(n)).ToArray();
        public IntervalPeaks Peaks { get; } = new();

        public IEnumerable<(string Name, long? Bytes)> Snapshot()
        {
            foreach (var group in Connections.GroupBy(c => c.Binding.NicName))
            {
                long? sum = null;
                foreach (var counter in group)
                {
                    long bytes = counter.Bytes;
                    if (bytes >= 0) sum = sum.GetValueOrDefault() + bytes;
                }
                yield return (group.Key, sum);
            }
        }

        public ConcurrentDictionary<string, int> EstablishedByNic { get; } = new();
        public ConcurrentDictionary<string, bool> UnicastByNic { get; } = new();
        public ConcurrentDictionary<string, ConcurrentQueue<string>> ErrorsByNic { get; } = new();
    }

    private static async Task<IPAddress> ResolveAsync(string host, AddressFamily family, CancellationToken ct)
    {
        string familyName = family == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
        bool MatchesFamily(IPAddress address) => address.AddressFamily == family && !address.IsIPv4MappedToIPv6;

        if (IPAddress.TryParse(host, out var literal))
        {
            if (MatchesFamily(literal)) return literal;
            throw new ArgumentException($"Destination '{host}' does not match the {familyName} benchmark family.");
        }

        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        return addresses.FirstOrDefault(MatchesFamily)
            ?? throw new ArgumentException($"Destination '{host}' has no {familyName} address.");
    }
}

/// <summary>
/// The two per-operation socket calls a benchmark connection task makes during transfer.
/// Extracted as an internal seam (same pattern as <see cref="IProcessResourceProbe"/>) so
/// the VELO-169 regression tests can inject — deterministically and cross-platform — the
/// raw Winsock abort (995 / <see cref="SocketError.OperationAborted"/>) that the Windows
/// runtime occasionally surfaces instead of an <see cref="OperationCanceledException"/>
/// when the run's own cancellation aborts an in-flight operation. Production uses
/// <see cref="SocketTransfer"/>, a direct pass-through; implementations are shared by all
/// connection tasks of a run and must therefore be thread-safe.
/// </summary>
internal interface ISocketTransfer
{
    ValueTask<int> SendAsync(Socket socket, byte[] payload, CancellationToken cancellationToken);
    ValueTask<int> ReceiveAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken);
}

/// <summary>Default <see cref="ISocketTransfer"/>: delegates straight to the socket.</summary>
internal sealed class SocketTransfer : ISocketTransfer
{
    public ValueTask<int> SendAsync(Socket socket, byte[] payload, CancellationToken cancellationToken)
        => socket.SendAsync(payload, SocketFlags.None, cancellationToken);

    public ValueTask<int> ReceiveAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken)
        => socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
}

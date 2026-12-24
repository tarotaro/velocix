namespace MultiLAN.Presentation.Services.Ipc;

/// <summary>
/// Tuning for <see cref="IpcServiceConnection"/> and its default pipe transport. The pipe
/// name must match the service's <c>MultiLANService:PipeName</c> (keep the ".v1" suffix in
/// sync with the protocol version).
/// </summary>
public sealed class IpcServiceConnectionOptions
{
    /// <summary>
    /// Named pipe name (Windows) / Unix domain socket name (development hosts). Defaults to
    /// the shared <see cref="MultiLAN.Core.Ipc.IpcProtocol.DefaultPipeName"/> constant, so the
    /// client cannot drift from the service's pipe name.
    /// </summary>
    public string PipeName { get; init; } = MultiLAN.Core.Ipc.IpcProtocol.DefaultPipeName;

    /// <summary>How long a single connect attempt waits for the service pipe to appear.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long one request/response exchange may take once connected.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Interval of the background refresh loop started by <see cref="IpcServiceConnection.StartPolling"/>.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Client-side cap for inbound response frames (defensive; the service enforces its own limit).</summary>
    public int MaxResponseBytes { get; init; } = MultiLAN.Core.Ipc.IpcProtocol.DefaultMaxResponseBytes;
}

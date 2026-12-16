namespace MultiLAN.Core.Engine;

/// <summary>Lifecycle state of a connection managed by <see cref="ConnectionEngine"/>.</summary>
public enum ConnectionStatus
{
    /// <summary>Open sequence started; no attempt has established yet.</summary>
    Pending,

    /// <summary>TCP handshake completed; the connection is usable.</summary>
    Established,

    /// <summary>All connect attempts failed, or an operation failed and terminated the connection.</summary>
    Failed,

    /// <summary>Aborted through a cancellation token before or during an operation.</summary>
    Cancelled,

    /// <summary>Closed gracefully by the caller or by engine disposal.</summary>
    Closed,
}

/// <summary>
/// Thrown by <see cref="ConnectionEngine.OpenAsync"/> when every connect attempt failed.
/// Carries the structured statistics of the failed connection (attempts, NICs, last
/// error) so callers and the engine snapshot can report why the open failed.
/// </summary>
public sealed class ConnectionOpenFailedException : Exception
{
    public ConnectionStatistics Statistics { get; }

    public ConnectionOpenFailedException(ConnectionStatistics statistics, Exception? innerException)
        : base(BuildMessage(statistics), innerException)
        => Statistics = statistics;

    private static string BuildMessage(ConnectionStatistics s) =>
        $"failed to open connection #{s.Id} to {s.RemoteEndPoint} after {s.ConnectAttempts} attempt(s)" +
        (s.FailureReason is null ? "." : $": {s.FailureReason}");
}

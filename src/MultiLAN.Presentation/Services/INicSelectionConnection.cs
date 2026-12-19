using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// Write side of the service connection for the NIC selection (VELO-56): set which candidate
/// NICs <b>new</b> connections may use. Mirrors <see cref="IProxyControlConnection"/> —
/// implementations never throw for service-side problems (only caller cancellation
/// propagates); failures come back as <see cref="NicSelectionCommandResult.Success"/> = false
/// with a reason.
///
/// Callers must obtain the user's explicit selection action before
/// <see cref="SelectNicsAsync"/>: the request carries the consent flag and the service
/// rejects requests without it. The selection only shapes new connections — established
/// connections are never migrated — and is not persisted across service restarts.
/// </summary>
public interface INicSelectionConnection
{
    /// <summary>
    /// Asks the service to select exactly <paramref name="nicNames"/> (candidate NIC names;
    /// an empty list = automatic mode, every candidate NIC).
    /// </summary>
    Task<NicSelectionCommandResult> SelectNicsAsync(IReadOnlyList<string> nicNames, CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a NIC-selection command.</summary>
/// <param name="Success">True when the service applied the selection.</param>
/// <param name="Selection">The service's selection state after the command (null when it could not be reached).</param>
/// <param name="ErrorCode">The service's error code, when it answered with an error.</param>
/// <param name="Error">Human-readable failure reason; null on success.</param>
public sealed record NicSelectionCommandResult(bool Success, IpcNicSelection? Selection, IpcErrorCode? ErrorCode, string? Error)
{
    public static NicSelectionCommandResult Ok(IpcNicSelection selection) => new(true, selection, null, null);

    public static NicSelectionCommandResult Fail(string error, IpcErrorCode? code = null) => new(false, null, code, error);
}

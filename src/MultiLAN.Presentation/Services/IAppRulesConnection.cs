using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// Write side of the per-application rules (VELO-103). Like <see cref="INicSelectionConnection"/>,
/// it never throws for service-side problems, and may only be called for a change the user made.
/// </summary>
public interface IAppRulesConnection
{
    /// <param name="baseRevision">Revision of the rules the user edited.</param>
    /// <param name="rules">The complete new rule set.</param>
    Task<AppRulesCommandResult> SetAppRulesAsync(
        string baseRevision, IReadOnlyList<AppRouteRule> rules, CancellationToken cancellationToken = default);
}

/// <param name="ErrorCode">The service's error code, when it answered with an error.</param>
/// <param name="Error">Human-readable failure reason; null on success.</param>
public sealed record AppRulesCommandResult(bool Success, IpcErrorCode? ErrorCode, string? Error);

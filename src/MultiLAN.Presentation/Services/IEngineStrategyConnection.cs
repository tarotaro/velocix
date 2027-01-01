namespace MultiLAN.Presentation.Services;

/// <summary>
/// Write side of the service's balancing strategy (VELO-295). Like <see cref="IAppRulesConnection"/>,
/// it never throws for service-side problems. The state itself arrives in <see cref="ServiceSnapshot.EngineStrategy"/>.
/// </summary>
public interface IEngineStrategyConnection
{
    /// <summary>Saves the strategy for the next service start, once; a fresh snapshot is pushed whatever the outcome.</summary>
    /// <param name="baseRevision">Revision of the state the user chose from.</param>
    /// <param name="strategy">One of the names the service supports.</param>
    /// <param name="userConsent">True only when the user confirmed this very change; the service refuses it otherwise.</param>
    Task<EngineStrategySaveResult> SetEngineStrategyAsync(
        string baseRevision, string strategy, bool userConsent, CancellationToken cancellationToken = default);

    /// <summary>Reads the service state again and pushes it; completes once the strategy has been read too, or could not be.</summary>
    Task RefreshAsync(CancellationToken cancellationToken = default);
}

public enum EngineStrategySaveOutcome
{
    /// <summary>The service confirmed the save.</summary>
    Saved,

    /// <summary>Not saved: the state was changed, or the service restarted, after the user had read it.</summary>
    Conflict,

    /// <summary>Not saved, for the reason in <see cref="EngineStrategySaveResult.Error"/>.</summary>
    Refused,

    /// <summary>No usable answer arrived. The service may or may not have saved the strategy.</summary>
    Unknown,
}

/// <param name="Error">Human-readable reason; null when saved.</param>
public sealed record EngineStrategySaveResult(EngineStrategySaveOutcome Outcome, string? Error = null);

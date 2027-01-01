using System.Text.Json;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Service.Settings;

namespace MultiLAN.Service.Engine;

/// <summary>The saved balancing strategy as used by the IPC request processor (VELO-294).</summary>
public interface IEngineStrategyControl
{
    IpcEngineStrategyResult Get();

    /// <summary>Saves a strategy, or throws <see cref="SettingsRejectedException"/> and changes nothing.</summary>
    IpcEngineStrategyResult Set(IpcEngineStrategySetParams parameters);
}

/// <summary>
/// Owns the user's explicit choice of balancing strategy and its file (VELO-294). The file is read once,
/// when the service starts; a later choice is saved at once but used from the next start, so that
/// choosing never replaces the running engine or closes connections.
///
/// Without a usable file the configured strategy applies (LeastConnections unless appsettings says
/// otherwise): a damaged file never stops the service, and is only replaced by an explicit choice.
/// </summary>
public sealed class EngineStrategyStore : IEngineStrategyControl
{
    private const int CurrentSchema = 1;

    // Listed one by one: a strategy added to the enum is not offered before it is meant to be.
    private static readonly LoadBalancingStrategy[] Supported =
    {
        LoadBalancingStrategy.RoundRobin,
        LoadBalancingStrategy.WeightedByLinkSpeed,
        LoadBalancingStrategy.LeastConnections,
        LoadBalancingStrategy.Adaptive,
    };

    private static readonly string[] SupportedNames = Supported.Select(s => s.ToString()).ToArray();

    private readonly ILogger _logger;
    private readonly SettingsFile? _file;
    private readonly object _lock = new();
    private LoadBalancingStrategy? _saved;

    // New for every save, and stored with it: naming the strategy instead would make an outdated
    // revision valid again once the same strategy is chosen a second time.
    private string _revision = NewRevision();

    // Sent in front of the saved revision, which outlives a restart: a confirmation given before the restart
    // must not save anything afterwards (VELO-296). Clients only echo the value, so older ones are covered too.
    private readonly string _runPrefix = NewRevision() + ".";
    private string _loadProblem = string.Empty;
    private bool _backUpBeforeSave;

    /// <param name="path">The settings file; null = nothing is loaded and no choice can be saved.</param>
    /// <param name="configured">Engine options that apply without a saved choice; null = engine defaults.</param>
    public EngineStrategyStore(string? path, EngineOptions? configured, ILogger logger)
        : this(path, configured, logger, new SettingsFileOperations())
    {
    }

    internal EngineStrategyStore(string? path, EngineOptions? configured, ILogger logger, SettingsFileOperations files)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _file = path is null ? null : new SettingsFile(path, "balancing strategy", logger, files);
        Load();

        EngineOptions options = configured ?? new EngineOptions();
        EffectiveOptions = _saved is { } saved ? options with { Strategy = saved } : options;
        _logger.LogInformation("Balancing strategy for new connections: {Strategy} ({Source})",
            EffectiveOptions.Strategy, _saved is null ? "no saved choice" : "saved choice");
    }

    /// <summary>The engine options of this service run. Not affected by <see cref="Set"/>.</summary>
    public EngineOptions EffectiveOptions { get; }

    public IpcEngineStrategyResult Get()
    {
        lock (_lock) return Current();
    }

    public IpcEngineStrategyResult Set(IpcEngineStrategySetParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        LoadBalancingStrategy strategy = Parse(parameters.Strategy)
            ?? throw new SettingsRejectedException(IpcErrorCode.InvalidParams, $"A supported strategy is required: {string.Join(", ", SupportedNames)}.");

        lock (_lock)
        {
            if (parameters.BaseRevision != Current().Revision)
                throw new SettingsRejectedException(IpcErrorCode.Conflict, parameters.BaseRevision?.StartsWith(_runPrefix, StringComparison.Ordinal) == true
                    ? "The balancing strategy was changed by another client."
                    : "The choice was not based on a state reported since this service started.");
            // A choice only matters after a restart, so one that would not survive it is refused.
            if (_file is null)
                throw new SettingsRejectedException(IpcErrorCode.OperationFailed, "This service runs without a settings file, so the strategy cannot be saved.");

            string revision = NewRevision();
            try
            {
                _file.Save(new StrategyFile(CurrentSchema, revision, strategy.ToString()), _backUpBeforeSave);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _file.TryLogWarning(ex, "The balancing strategy could not be saved; the previous choice is kept");
                throw new SettingsRejectedException(IpcErrorCode.OperationFailed, "The settings file could not be written (see service log).", ex);
            }
            _saved = strategy;
            _revision = revision;
            _loadProblem = string.Empty;
            _backUpBeforeSave = false;
            return Current();
        }
    }

    private IpcEngineStrategyResult Current() => new()
    {
        Active = EffectiveOptions.Strategy.ToString(),
        Saved = _saved?.ToString(),
        RestartRequired = _saved is { } saved && saved != EffectiveOptions.Strategy,
        Supported = SupportedNames,
        Revision = _runPrefix + _revision,
        IsPersistent = _file is not null,
        Detail = _loadProblem,
    };

    private static string NewRevision() => Guid.NewGuid().ToString("N");

    /// <summary>By name only: <see cref="Enum.TryParse{TEnum}(string, out TEnum)"/> would also accept numbers and lists.</summary>
    private static LoadBalancingStrategy? Parse(string? name)
    {
        int index = Array.FindIndex(SupportedNames, s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? null : Supported[index];
    }

    private void Load()
    {
        try
        {
            if (_file?.Read() is not { } text) return;
            StrategyFile file = JsonSerializer.Deserialize<StrategyFile>(text, SettingsFile.Json) ?? throw new JsonException("The file is empty.");
            if (file.Schema != CurrentSchema) throw new JsonException($"Unsupported file (schema {file.Schema}).");
            if (string.IsNullOrWhiteSpace(file.Revision)) throw new JsonException("The file has no revision.");
            _saved = Parse(file.Strategy) ?? throw new JsonException("The file names no supported strategy.");
            _revision = file.Revision;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            _backUpBeforeSave = true;
            _logger.LogWarning(ex, "The balancing strategy file cannot be used; the configured strategy applies");
            _loadProblem = "The saved strategy cannot be read (see service log); the configured one is used.";
        }
    }

    private sealed record StrategyFile(int Schema, string? Revision, string? Strategy);
}

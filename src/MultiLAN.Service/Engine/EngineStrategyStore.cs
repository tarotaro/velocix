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

    private readonly string? _path;
    private readonly ILogger _logger;
    private readonly SettingsFile? _file;
    private readonly object _lock = new();
    private LoadBalancingStrategy? _saved;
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
        _path = path;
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
                throw new SettingsRejectedException(IpcErrorCode.Conflict, "The balancing strategy was changed by another client.");
            // A choice only matters after a restart, so one that would not survive it is refused.
            if (_file is null)
                throw new SettingsRejectedException(IpcErrorCode.OperationFailed, "This service runs without a settings file, so the strategy cannot be saved.");

            try
            {
                _file.Save(new StrategyFile(CurrentSchema, strategy.ToString()), _backUpBeforeSave);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _file.TryLogWarning(ex, "The balancing strategy could not be saved; the previous choice is kept");
                throw new SettingsRejectedException(IpcErrorCode.OperationFailed, "The settings file could not be written (see service log).", ex);
            }
            _saved = strategy;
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
        Revision = _saved?.ToString() ?? "none",
        IsPersistent = _file is not null,
        Detail = _loadProblem,
    };

    /// <summary>By name only: <see cref="Enum.TryParse{TEnum}(string, out TEnum)"/> would also accept numbers and lists.</summary>
    private static LoadBalancingStrategy? Parse(string? name)
    {
        int index = Array.FindIndex(SupportedNames, s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? null : Supported[index];
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            StrategyFile file = JsonSerializer.Deserialize<StrategyFile>(File.ReadAllText(_path), SettingsFile.Json) ?? throw new JsonException("The file is empty.");
            if (file.Schema != CurrentSchema) throw new JsonException($"Unsupported file (schema {file.Schema}).");
            _saved = Parse(file.Strategy) ?? throw new JsonException("The file names no supported strategy.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            _backUpBeforeSave = true;
            _logger.LogWarning(ex, "The balancing strategy file cannot be used; the configured strategy applies");
            _loadProblem = "The saved strategy cannot be read (see service log); the configured one is used.";
        }
    }

    private sealed record StrategyFile(int Schema, string? Strategy);
}

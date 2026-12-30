using System.Text.Json;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Service.Apps;

/// <summary>Per-application rules as used by the IPC request processor (VELO-103).</summary>
public interface IAppRulesControl
{
    IpcAppRulesResult Get();

    /// <summary>Replaces all rules, or throws <see cref="AppRulesRejectedException"/> and changes nothing.</summary>
    IpcAppRulesResult Set(IpcAppRulesSetParams parameters);
}

/// <summary>A change was refused; <see cref="Code"/> is what the client is told.</summary>
public sealed class AppRulesRejectedException(IpcErrorCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    public IpcErrorCode Code => code;
}

/// <summary>
/// Owns the per-application routing rules and their file. The service is the only writer
/// (docs/ARCHITECTURE.md §5): a change is validated, checked against the revision it was based on,
/// written through a temporary file and only then takes effect.
///
/// The rules are stored, not enforced — no traffic depends on them until the WFP phase
/// (docs/adr/0012) — so a file that cannot be read never stops the service.
/// </summary>
public sealed class AppRulesStore : IAppRulesControl
{
    private const int CurrentSchema = 1;

    private static readonly JsonSerializerOptions Json = new(IpcJson.Options) { WriteIndented = true };

    private readonly string? _path;
    private readonly ILogger _logger;
    private readonly Func<IEnumerable<string>> _virtualNics;
    private readonly AppRulesFileOperations _files;
    private readonly object _lock = new();
    private IReadOnlyList<AppRouteRule> _stored = Array.Empty<AppRouteRule>();
    private string _loadProblem = string.Empty;
    private int _reportedVirtual;
    private bool _backUpBeforeSave;

    /// <param name="path">The rules file; null = memory only.</param>
    /// <param name="virtualNics">Names of the current virtual/VPN adapters, which no rule may name.</param>
    public AppRulesStore(string? path, ILogger logger, Func<IEnumerable<string>> virtualNics)
        : this(path, logger, virtualNics, new AppRulesFileOperations())
    {
    }

    /// <summary>Tests replace single file operations to make them fail at a known point.</summary>
    internal AppRulesStore(string? path, ILogger logger, Func<IEnumerable<string>> virtualNics, AppRulesFileOperations files)
    {
        _files = files;
        _path = path;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _virtualNics = virtualNics ?? throw new ArgumentNullException(nameof(virtualNics));
        Load();
    }

    public IpcAppRulesResult Get()
    {
        lock (_lock) return Current(VirtualNics());
    }

    /// <summary>
    /// The stored rules as they apply now. A rule whose NIC has turned out to be a virtual/VPN
    /// adapter counts as excluded, i.e. ordinary Windows routing (fail-open). Evaluated on every
    /// read, because the rules are loaded before the first NIC detection and a VPN can come up at
    /// any time. The stored rule is left alone, also when other rules are edited meanwhile
    /// (<see cref="KeepDisabledNics"/>), so it recovers if the NIC becomes physical again.
    /// </summary>
    private IpcAppRulesResult Current(HashSet<string> virtualNics)
    {
        AppRouteRule[] disabled = _stored.Where(r => NamesAny(virtualNics, r)).ToArray();
        if (disabled.Length != _reportedVirtual)
        {
            _reportedVirtual = disabled.Length;
            if (disabled.Length > 0) _logger.LogWarning("{Count} per-application rule(s) name a virtual/VPN adapter and are treated as excluded", disabled.Length);
        }
        string detail = _loadProblem;
        if (disabled.Length > 0)
        {
            string names = string.Join(", ", disabled.Select(r => r.NicName).Distinct(StringComparer.OrdinalIgnoreCase));
            detail = $"{detail} {disabled.Length} rule(s) name a virtual/VPN adapter ({names}) and are treated as excluded.".TrimStart();
        }
        AppRouteRule[] rules = _stored.Select(r => NamesAny(virtualNics, r) ? new AppRouteRule(r.ExecutablePath, AppRouteMode.Excluded) : r).ToArray();
        return new IpcAppRulesResult
        {
            Rules = rules,
            Revision = AppRouteRevision.Of(rules),
            IsPersistent = _path is not null,
            Detail = detail,
        };
    }

    private HashSet<string> VirtualNics() => new(_virtualNics(), StringComparer.OrdinalIgnoreCase);

    private static bool NamesAny(HashSet<string> nics, AppRouteRule rule) => rule.NicName is { } nic && nics.Contains(nic);

    public IpcAppRulesResult Set(IpcAppRulesSetParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        lock (_lock)
        {
            // One reading for all steps: the revision vouches for what the client saw only as long as
            // the same NICs count as virtual.
            HashSet<string> virtualNics = VirtualNics();
            IReadOnlyList<AppRouteRule> rules = Validate(parameters.Rules, virtualNics);
            if (parameters.BaseRevision != Current(virtualNics).Revision)
                throw new AppRulesRejectedException(IpcErrorCode.Conflict, "The per-application rules were changed by another client.");
            rules = KeepDisabledNics(rules, virtualNics);

            try
            {
                Save(rules);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryLogWarning(ex, "Per-application rules could not be saved; the previous rules stay in effect");
                throw new AppRulesRejectedException(IpcErrorCode.OperationFailed, "The rules file could not be written (see service log).", ex);
            }
            _stored = rules;
            _loadProblem = string.Empty;
            return Current(VirtualNics());
        }
    }

    /// <summary>
    /// Clients send all rules back as they were shown, so a rule that <see cref="Current"/> reported as
    /// excluded because of its NIC, and that is still excluded, was not edited: its stored NIC is kept
    /// (VELO-135). Any other route, or leaving the rule out, is an edit and drops the NIC.
    /// </summary>
    private IReadOnlyList<AppRouteRule> KeepDisabledNics(IReadOnlyList<AppRouteRule> rules, HashSet<string> virtualNics)
    {
        Dictionary<string, AppRouteRule> disabled = _stored.Where(r => NamesAny(virtualNics, r))
            .ToDictionary(r => r.ExecutablePath, StringComparer.OrdinalIgnoreCase);
        return rules.Select(r => r.Mode == AppRouteMode.Excluded && disabled.TryGetValue(r.ExecutablePath, out AppRouteRule? stored) ? stored : r).ToArray();
    }

    private static IReadOnlyList<AppRouteRule> Validate(IReadOnlyList<AppRouteRule?>? requested, HashSet<string> virtualNics)
    {
        static AppRulesRejectedException Invalid(string message) => new(IpcErrorCode.InvalidParams, message);

        if (requested is null) throw Invalid("A rule list is required.");
        if (requested.Count > AppRouteRule.MaxRules) throw Invalid($"At most {AppRouteRule.MaxRules} rules are accepted.");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rules = new List<AppRouteRule>(requested.Count);
        for (int i = 0; i < requested.Count; i++)
        {
            AppRouteRule rule = AppRouteRule.Normalize(requested[i])
                ?? throw Invalid($"Rule {i + 1} is invalid: it needs the full path of an .exe file and, for a specific NIC, its name.");
            if (!paths.Add(rule.ExecutablePath)) throw Invalid($"Rule {i + 1} repeats an application.");
            // A NIC that is merely absent is fine: the rule fails open until it returns.
            if (NamesAny(virtualNics, rule)) throw Invalid($"Rule {i + 1} names a virtual/VPN adapter: {rule.NicName}.");
            rules.Add(rule);
        }
        return rules;
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            RulesFile file = JsonSerializer.Deserialize<RulesFile>(File.ReadAllText(_path), Json) ?? throw new JsonException("The file is empty.");
            if (file.Schema != CurrentSchema || file.Rules is null)
                throw new JsonException($"Unsupported file (schema {file.Schema}).");

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<AppRouteRule> usable = file.Rules.Select(AppRouteRule.Normalize).OfType<AppRouteRule>()
                .Where(r => paths.Add(r.ExecutablePath)).Take(AppRouteRule.MaxRules).ToList();
            int dropped = file.Rules.Count - usable.Count;
            _stored = usable;
            if (dropped == 0) return;

            _backUpBeforeSave = true;
            _logger.LogWarning("{Count} invalid per-application rule(s) ignored", dropped);
            _loadProblem = $"{dropped} invalid rule(s) ignored.";
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            _backUpBeforeSave = true;
            _logger.LogWarning(ex, "The per-application rules file cannot be read; starting without rules");
            _loadProblem = "The rules file cannot be read (see service log).";
        }
    }

    private void Save(IReadOnlyList<AppRouteRule> rules)
    {
        if (_path is null) return;
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        if (_backUpBeforeSave && File.Exists(_path)) File.Copy(_path, _path + ".bak", overwrite: true);
        string temporary = Path.Combine(directory, Path.GetRandomFileName());
        Stream stream = _files.CreateTemporary(temporary);
        try
        {
            using (stream)
                JsonSerializer.Serialize(stream, new RulesFile(CurrentSchema, rules), Json);
            _files.Replace(temporary, _path);
        }
        catch
        {
            RemoveTemporary(temporary);
            throw;
        }
        _backUpBeforeSave = false;
    }

    /// <summary>
    /// Cleans up after a failed save. Never throws: that would replace the exception which says why the
    /// save failed (VELO-269), so a failure here is only logged.
    /// </summary>
    private void RemoveTemporary(string temporary)
    {
        try
        {
            _files.DeleteTemporary(temporary);
        }
        catch (Exception ex)
        {
            TryLogWarning(ex, "The temporary per-application rules file {File} could not be removed after a failed save", Path.GetFileName(temporary));
        }
    }

    /// <summary>
    /// Logs while a failed save is being reported. Best effort: loggers may throw (a provider's
    /// failure arrives as an <see cref="AggregateException"/>), which must not replace the save's exception.
    /// </summary>
    private void TryLogWarning(Exception error, string message, params object?[] args)
    {
        try
        {
            _logger.LogWarning(error, message, args);
        }
        catch (Exception)
        {
            // Nowhere left to report it; the caller still gets the save's own failure.
        }
    }

    private sealed record RulesFile(int Schema, IReadOnlyList<AppRouteRule?>? Rules);
}

/// <summary>The file operations of a save that work on its temporary file.</summary>
internal sealed class AppRulesFileOperations
{
    public Func<string, Stream> CreateTemporary { get; init; } =
        path => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    public Action<string, string> Replace { get; init; } =
        (temporary, destination) => File.Move(temporary, destination, overwrite: true);

    public Action<string> DeleteTemporary { get; init; } = File.Delete;
}

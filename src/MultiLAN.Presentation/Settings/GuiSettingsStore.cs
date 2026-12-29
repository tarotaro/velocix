using System.Text.Json;

namespace MultiLAN.Presentation.Settings;

/// <summary>Durable storage of <see cref="GuiSettings"/>.</summary>
public interface IGuiSettingsStore
{
    /// <summary>The stored settings; null when there are none. Throws when they cannot be read.</summary>
    GuiSettings? Load();

    /// <summary>Replaces the stored settings. Throws when they cannot be written.</summary>
    void Save(GuiSettings settings);
}

/// <summary>
/// Keeps the settings as a JSON file. Writes go through a temporary file, so a crash cannot leave
/// a half-written one. A file that could not be read is copied to <c>.bak</c> before it is first
/// overwritten.
/// </summary>
public sealed class JsonFileGuiSettingsStore : IGuiSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private bool _backUpBeforeSave;

    public JsonFileGuiSettingsStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    /// <summary>The per-user location (<c>%LOCALAPPDATA%\VELOCIX\gui-settings.json</c>).</summary>
    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VELOCIX", "gui-settings.json");

    public GuiSettings? Load()
    {
        if (!File.Exists(_path)) return null;
        try
        {
            GuiSettings settings = JsonSerializer.Deserialize<GuiSettings>(File.ReadAllText(_path), Json)
                ?? throw new JsonException("The settings file is empty.");
            if (settings.Schema != GuiSettings.CurrentSchema)
                throw new JsonException($"Unsupported settings schema {settings.Schema}.");
            return settings;
        }
        catch
        {
            _backUpBeforeSave = true;
            throw;
        }
    }

    public void Save(GuiSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Path.GetDirectoryName(_path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        if (_backUpBeforeSave && File.Exists(_path)) File.Copy(_path, _path + ".bak", overwrite: true);
        _backUpBeforeSave = false;

        string temporary = Path.Combine(Path.GetDirectoryName(_path) ?? "", Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, settings, Json);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}

/// <summary>
/// The current settings, shared by the view models. Never throws: when the file cannot be read
/// the defaults apply, and when it cannot be written the change applies to this run only — both
/// are reported through <see cref="Problem"/>. Not thread-safe (UI thread only).
/// </summary>
public sealed class GuiSettingsSession
{
    private readonly IGuiSettingsStore? _store;

    /// <param name="store">Null = keep the settings in memory only (designer, tests).</param>
    public GuiSettingsSession(IGuiSettingsStore? store = null)
    {
        _store = store;
        try
        {
            Current = (store?.Load() ?? new GuiSettings()).Sanitize();
        }
        catch (Exception ex)
        {
            Current = new GuiSettings();
            Problem = new GuiSettingsProblem(IsSaveFailure: false, ex.Message);
        }
    }

    public GuiSettings Current { get; private set; }

    /// <summary>The last load/save failure; cleared by the next successful save.</summary>
    public GuiSettingsProblem? Problem { get; private set; }

    public event EventHandler? Changed;

    public void Update(Func<GuiSettings, GuiSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Current = change(Current).Sanitize();
        try
        {
            _store?.Save(Current);
            Problem = null;
        }
        catch (Exception ex)
        {
            Problem = new GuiSettingsProblem(IsSaveFailure: true, ex.Message);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <param name="IsSaveFailure">True = saving failed; false = loading failed.</param>
public sealed record GuiSettingsProblem(bool IsSaveFailure, string Reason);

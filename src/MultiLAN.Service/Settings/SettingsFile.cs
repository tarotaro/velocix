using System.Text.Json;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Service.Settings;

/// <summary>A settings change was refused and changed nothing; <see cref="Code"/> is what the client is told.</summary>
public sealed class SettingsRejectedException(IpcErrorCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    public IpcErrorCode Code => code;
}

/// <summary>
/// Writes one settings file of the service (docs/ARCHITECTURE.md §5): through a temporary file that
/// replaces the old one only when it is complete, so a failed save leaves the previous file as it was.
/// </summary>
/// <param name="description">Names the settings in log messages.</param>
internal sealed class SettingsFile(string path, string description, ILogger logger, SettingsFileOperations files)
{
    public static JsonSerializerOptions Json { get; } = new(IpcJson.Options) { WriteIndented = true };

    /// <summary>
    /// The file's text, or null when it does not exist yet. Anything else that prevents reading throws:
    /// <see cref="File.Exists"/> would report an unreadable file as a missing one.
    /// </summary>
    public string? Read()
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <param name="backUp">
    /// Keep a copy of the current file as <c>.bak</c>, because it could not be read completely. If that
    /// fails, so does the save: the file is never replaced without the copy.
    /// </param>
    public void Save<T>(T content, bool backUp)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        if (backUp) BackUp();
        string temporary = Path.Combine(directory, Path.GetRandomFileName());
        Stream stream = files.CreateTemporary(temporary);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, content, Json);
                // On disk before it replaces the old file, or a power loss could leave an empty one.
                if (stream is FileStream file) file.Flush(flushToDisk: true);
            }
            files.Replace(temporary, path);
        }
        catch
        {
            RemoveTemporary(temporary);
            throw;
        }
    }

    private void BackUp()
    {
        try
        {
            File.Copy(path, path + ".bak", overwrite: true);
        }
        catch (FileNotFoundException)
        {
            // Removed since it was read: nothing left to keep.
        }
    }

    /// <summary>
    /// Cleans up after a failed save. Never throws: that would replace the exception which says why the
    /// save failed (VELO-269), so a failure here is only logged.
    /// </summary>
    private void RemoveTemporary(string temporary)
    {
        try
        {
            files.DeleteTemporary(temporary);
        }
        catch (Exception ex)
        {
            TryLogWarning(ex, "The temporary {Description} file {File} could not be removed after a failed save", description, Path.GetFileName(temporary));
        }
    }

    /// <summary>
    /// Logs while a failed save is being reported. Best effort: loggers may throw (a provider's
    /// failure arrives as an <see cref="AggregateException"/>), which must not replace the save's exception.
    /// </summary>
    public void TryLogWarning(Exception error, string message, params object?[] args)
    {
        try
        {
            logger.LogWarning(error, message, args);
        }
        catch (Exception)
        {
            // Nowhere left to report it; the caller still gets the save's own failure.
        }
    }
}

/// <summary>The file operations of a save that work on its temporary file; tests make single ones fail.</summary>
internal sealed class SettingsFileOperations
{
    public Func<string, Stream> CreateTemporary { get; init; } =
        path => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    public Action<string, string> Replace { get; init; } =
        (temporary, destination) => File.Move(temporary, destination, overwrite: true);

    public Action<string> DeleteTemporary { get; init; } = File.Delete;
}

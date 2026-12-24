using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MultiLAN.Service.Logging;

/// <summary>
/// Structured file log (VELO-98): one JSON object per line, so acceptance evidence survives
/// without relying on the Windows event log, which only records warnings and above by default.
///
/// Logging never blocks or fails the service: callers only queue a line, one background thread
/// writes it. When the file cannot be written the thread keeps retrying; once the queue is full
/// new lines are dropped, and the number of dropped lines is written as soon as writing works.
/// </summary>
[ProviderAlias("VelocixFile")]
internal sealed class FileLoggerProvider : ILoggerProvider
{
    private const int QueueCapacity = 2048;
    private const int MaxLineBytes = 16 * 1024; // well below FileLogOptions.MinMaxFileBytes
    private const int MaxTextLength = 4096;
    private const int MaxPropertyLength = 512;
    private const int MaxProperties = 16;
    private const int TruncatedTextLength = 1024; // two such texts fit MaxLineBytes even fully escaped

    private static readonly TimeSpan FlushOnDispose = TimeSpan.FromSeconds(5);

    // Relaxed only means that "->", "'" and Japanese NIC names stay searchable; quotes,
    // backslashes and control characters are still escaped, so input cannot forge a line.
    private static readonly JsonWriterOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly BlockingCollection<byte[]> _queue = new(QueueCapacity);
    private readonly ManualResetEventSlim _stopping = new();
    private readonly RollingLogFile _file;
    private readonly TimeSpan _retryDelay;
    private readonly Thread _writer;
    private long _dropped;
    private readonly object _stateLock = new();
    private Exception? _failure;
    private Action<Exception?>? _stateChanged;

    public FileLoggerProvider(FileLogOptions options, TimeSpan? retryDelay = null)
    {
        _file = new RollingLogFile(options.Directory, options.MaxFileBytes, options.MaxFiles);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(5);
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "VELOCIX file log" };
        _writer.Start();
    }

    /// <summary>
    /// Called on the writer thread when writing starts to fail (with the error) and when it works
    /// again (null). Once per change, not per line. The writer starts before a callback can be set,
    /// so a failure that already happened is reported while setting it, on the setting thread.
    /// </summary>
    public Action<Exception?>? StateChanged
    {
        get { lock (_stateLock) return _stateChanged; }
        set
        {
            lock (_stateLock)
            {
                _stateChanged = value;
                if (_failure is not null) ReportState();
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <summary>Writes what is queued, but gives up after a few seconds if the disk hangs.</summary>
    public void Dispose()
    {
        if (_queue.IsAddingCompleted) return;
        _queue.CompleteAdding();
        _stopping.Set();
        if (Thread.CurrentThread != _writer) _writer.Join(FlushOnDispose);
    }

    private void Enqueue(byte[] line)
    {
        try
        {
            if (_queue.TryAdd(line)) return;
        }
        catch (InvalidOperationException)
        {
            return; // disposed
        }
        Interlocked.Increment(ref _dropped);
    }

    private void WriteLoop()
    {
        try
        {
            foreach (byte[] line in _queue.GetConsumingEnumerable())
            {
                while (!TryWrite(line))
                {
                    // Stopping: one attempt per line is enough, the process must be able to exit.
                    if (_stopping.IsSet) return;
                    _stopping.Wait(_retryDelay);
                }
            }
        }
        finally
        {
            _file.Dispose();
        }
    }

    private bool TryWrite(byte[] line)
    {
        try
        {
            _file.Append(line);
            WriteDroppedCount();
        }
        catch (Exception ex)
        {
            SetFailure(ex);
            return false;
        }
        SetFailure(null);
        return true;
    }

    private void WriteDroppedCount()
    {
        long dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped == 0) return;
        try
        {
            _file.Append(Format(typeof(FileLoggerProvider).FullName!, LogLevel.Warning, default,
                $"{dropped} log line(s) were dropped because the log file could not be written fast enough",
                [new("DroppedLines", dropped)], null));
        }
        catch
        {
            // The caller's line is written already; keep the count and let the next line report the failure.
            Interlocked.Add(ref _dropped, dropped);
        }
    }

    private void SetFailure(Exception? error)
    {
        lock (_stateLock)
        {
            bool changed = (_failure is null) != (error is null);
            _failure = error;
            if (changed) ReportState();
        }
    }

    private void ReportState()
    {
        try { _stateChanged?.Invoke(_failure); }
        catch { /* reporting a logging problem must not end the writer thread */ }
    }

    private static byte[] Format(string category, LogLevel level, EventId eventId, string message,
        IReadOnlyList<KeyValuePair<string, object?>>? properties, Exception? exception)
    {
        message = LogRedactor.Redact(message);
        string? error = exception is null ? null : LogRedactor.Redact(Describe(exception));

        byte[] line = Serialize(category, level, eventId, Truncate(message, MaxTextLength), properties,
            error is null ? null : Truncate(error, MaxTextLength), truncated: false);
        return line.Length <= MaxLineBytes
            ? line
            : Serialize(category, level, eventId, Truncate(message, TruncatedTextLength), null,
                error is null ? null : Truncate(error, TruncatedTextLength), truncated: true);
    }

    private static byte[] Serialize(string category, LogLevel level, EventId eventId, string message,
        IReadOnlyList<KeyValuePair<string, object?>>? properties, string? error, bool truncated)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, JsonOptions))
        {
            json.WriteStartObject();
            json.WriteString("time", DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            json.WriteString("level", level.ToString());
            json.WriteString("category", category);
            json.WriteNumber("pid", Environment.ProcessId);
            if (eventId.Id != 0) json.WriteNumber("eventId", eventId.Id);
            json.WriteString("message", message);
            if (error is not null) json.WriteString("exception", error);
            if (truncated) json.WriteBoolean("truncated", true);
            WriteProperties(json, properties);
            json.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    private static void WriteProperties(Utf8JsonWriter json, IReadOnlyList<KeyValuePair<string, object?>>? properties)
    {
        if (properties is null) return;
        bool started = false;
        foreach ((string name, object? value) in properties.Take(MaxProperties + 1))
        {
            if (name == "{OriginalFormat}") continue;
            if (!started)
            {
                json.WriteStartObject("properties");
                started = true;
            }
            json.WritePropertyName(name);
            if (LogRedactor.IsSensitiveName(name)) json.WriteStringValue(LogRedactor.Mask);
            else if (value is null) json.WriteNullValue();
            else if (value is bool flag) json.WriteBooleanValue(flag);
            else if (value is int or long or uint or ushort or short or byte) json.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            else if (value is double number && double.IsFinite(number)) json.WriteNumberValue(number);
            else json.WriteStringValue(Truncate(LogRedactor.Redact(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""), MaxPropertyLength));
        }
        if (started) json.WriteEndObject();
    }

    /// <summary>Types and messages only; the console and the event log keep the stack trace.</summary>
    private static string Describe(Exception exception)
    {
        var text = new StringBuilder();
        Exception? current = exception;
        for (int depth = 0; current is not null && depth < 5; depth++, current = current.InnerException)
        {
            if (depth > 0) text.Append(" ---> ");
            text.Append(current.GetType().FullName).Append(": ").Append(current.Message);
        }
        return text.ToString();
    }

    private static string Truncate(string text, int length)
    {
        if (text.Length <= length) return text;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || eventId == ServiceLogEvents.ReadRequestCompleted) return;
            try
            {
                provider.Enqueue(Format(category, logLevel, eventId, formatter(state, exception),
                    state as IReadOnlyList<KeyValuePair<string, object?>>, exception));
            }
            catch (Exception)
            {
                Interlocked.Increment(ref provider._dropped); // a line that cannot be formatted is counted as lost
            }
        }
    }
}

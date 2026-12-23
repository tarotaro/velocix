using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace MultiLAN.Service.Tests;

/// <summary>
/// One captured log entry (VELO-74 test support).
/// </summary>
/// <param name="Category">The logger category that produced the entry.</param>
/// <param name="Level">The log level.</param>
/// <param name="Message">The formatted message (template placeholders resolved).</param>
/// <param name="Exception">The attached exception, if any.</param>
/// <param name="Properties">The structured properties of the message template (VELO-90).</param>
internal sealed record CapturedLogEntry(string Category, LogLevel Level, string Message, Exception? Exception,
    IReadOnlyDictionary<string, object?> Properties);

/// <summary>
/// Minimal in-memory <see cref="ILoggerFactory"/> for the host's startup-log assertions
/// (VELO-74): records every entry every category emits, so tests can verify the exact
/// lines the service writes (e.g. the power-notification registration result) without
/// a console or the event log. Not a general-purpose test double — it captures only.
/// </summary>
internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();

    /// <summary>All entries captured so far, in emission order (snapshot).</summary>
    public IReadOnlyList<CapturedLogEntry> Entries => _entries.ToArray();

    /// <summary>Entries whose formatted message contains <paramref name="fragment"/>.</summary>
    public IReadOnlyList<CapturedLogEntry> WithMessageContaining(string fragment)
        => _entries.Where(e => e.Message.Contains(fragment, StringComparison.Ordinal)).ToArray();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

    public void AddProvider(ILoggerProvider provider) { /* capture-only factory: no providers */ }

    public void RemoveProvider(ILoggerProvider provider) { /* no providers were added */ }

    public void Dispose() { /* nothing to release */ }

    private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLogEntry> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => new Scope();

        public bool IsEnabled(LogLevel logLevel) => true; // capture everything; tests filter by level

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => sink.Enqueue(new CapturedLogEntry(category, logLevel, formatter(state, exception), exception,
                (state as IEnumerable<KeyValuePair<string, object?>> ?? []).ToDictionary(p => p.Key, p => p.Value)));

        private sealed class Scope : IDisposable
        {
            public void Dispose() { }
        }
    }
}

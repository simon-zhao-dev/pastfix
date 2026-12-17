using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace PastFix.TestSupport;

/// <summary>One log call as a test sees it: the level, the rendered message, the state's values and the exception.</summary>
public sealed record LogEntry(
    string Category, LogLevel Level, EventId EventId, string Message, IReadOnlyDictionary<string, object?> State, string? Exception)
{
    /// <summary>Everything the line could show: the message, every state key and value, and the exception with its trace.</summary>
    public string Everything =>
        string.Join('\n', [Category, Message, .. State.Select(s => $"{s.Key}={s.Value}"), Exception ?? ""]);
}

/// <summary>Keeps every log entry in memory, so a test can check what the app logs (and what it must never log).</summary>
public sealed class InMemoryLogProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = new Dictionary<string, object?>();
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs)
                {
                    values[key] = value;
                }
            }

            entries.Enqueue(new LogEntry(category, logLevel, eventId, formatter(state, exception), values, exception?.ToString()));
        }
    }
}

using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>Logger koji pamti ispisane redove, da test provjeri šta se upisuje u log.</summary>
public sealed class ListLogger : ILogger
{
    public List<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
}

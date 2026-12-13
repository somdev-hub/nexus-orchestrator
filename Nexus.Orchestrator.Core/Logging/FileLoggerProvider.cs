using Microsoft.Extensions.Logging;

namespace Nexus.Orchestrator.Core.Logging;

/// <summary>
/// Minimal file logger. One file per day under the given folder, bounded to
/// <see cref="MaxFileBytes"/> so a noisy debug session cannot fill the disk. Deliberately
/// dependency-free: the brief allows Microsoft.Extensions.* but no third-party log stack.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private const long MaxFileBytes = 16 * 1024 * 1024;

    private readonly string _directory;
    private readonly object _gate = new();
    private readonly LogLevel _minimumLevel;

    private DateTime _currentDay = DateTime.MinValue;
    private string _currentPath = string.Empty;
    private bool _truncationNoted;

    public FileLoggerProvider(string directory, LogLevel minimumLevel = LogLevel.Information)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        _directory = directory;
        _minimumLevel = minimumLevel;
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        // The logger opens the file per write, so there is nothing to flush.
    }

    internal bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= _minimumLevel;

    internal void Write(string category, LogLevel level, string message, Exception? exception)
    {
        try
        {
            var line = FormatLine(category, level, message, exception);

            lock (_gate)
            {
                if (!EnsureWritableFile())
                {
                    return;
                }

                File.AppendAllText(_currentPath, line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Logging must never take the app down.
        }
    }

    private bool EnsureWritableFile()
    {
        var today = DateTime.Today;
        var path = Path.Combine(_directory, $"app-{today:yyyyMMdd}.log");

        if (today != _currentDay || !string.Equals(path, _currentPath, StringComparison.Ordinal))
        {
            _currentDay = today;
            _currentPath = path;
            _truncationNoted = false;
            Directory.CreateDirectory(_directory);
        }

        if (_truncationNoted)
        {
            return false;
        }

        var length = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (length < MaxFileBytes)
        {
            return true;
        }

        _truncationNoted = true;
        File.AppendAllText(
            path,
            $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [WRN] app: log file size cap reached; further entries are dropped.{Environment.NewLine}");
        return false;
    }

    private static string FormatLine(
        string category,
        LogLevel level,
        string message,
        Exception? exception)
    {
        var builder = new System.Text.StringBuilder(160);
        builder
            .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
            .Append(" [")
            .Append(Tag(level))
            .Append("] ")
            .Append(category)
            .Append(": ")
            .Append(message);

        if (exception is not null)
        {
            builder
                .AppendLine()
                .Append(exception);
        }

        builder.AppendLine();
        return builder.ToString();
    }

    private static string Tag(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "NON"
    };

    private sealed class FileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => _provider.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || formatter is null)
            {
                return;
            }

            _provider.Write(_category, logLevel, formatter(state, exception), exception);
        }
    }
}

using Microsoft.Extensions.Logging;

namespace PocketHub.Pc.Windows;

/// <summary>A small log file next to the settings, kept under about 1 MB with one old copy.</summary>
internal sealed class FileLog
{
    private const long MaxBytes = 1024 * 1024;
    private readonly object _gate = new();

    public FileLog(string path) => Path = path;

    public string Path { get; }

    public void Write(string level, string category, string message)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                var info = new FileInfo(Path);
                if (info.Exists && info.Length > MaxBytes) File.Move(Path, Path + ".old", overwrite: true);
                File.AppendAllText(Path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {level,-5} {category}: {message}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Logging must never take the app down, nor the command Apollo waits for before a game.
            }
        }
    }

    public void Info(string message) => Write("info", "app", message);
}

internal sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly FileLog _log;

    public FileLoggerProvider(FileLog log) => _log = log;

    public ILogger CreateLogger(string categoryName) => new FileLogger(_log, categoryName.Split('.')[^1]);

    public void Dispose()
    {
    }

    private sealed class FileLogger(FileLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= (category is "PcSupervisor" or "PlayniteStore" or "GameControl" or "AppLibrary" ? LogLevel.Information : LogLevel.Warning);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = formatter(state, exception);
            if (exception is not null) message += " | " + exception.GetType().Name + ": " + exception.Message;
            log.Write(logLevel.ToString().ToLowerInvariant(), category, message);
        }
    }
}

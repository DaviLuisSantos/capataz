using System.Globalization;
using System.Text;

namespace Capataz.Server;

/// <summary>
/// Appends the server log to one file, so a server started in the background leaves a trace. When a line would push the
/// file past the size limit, the file becomes <c>&lt;name&gt;.1</c> (replacing the previous one) and a new one starts.
/// Level filtering is the host's. A failure to write drops the line: logging never breaks the server.
/// </summary>
[ProviderAlias("File")]
public sealed class FileLoggerProvider(string path, long maxBytes = FileLoggerProvider.DefaultMaxBytes) : ILoggerProvider
{
    public const long DefaultMaxBytes = 5 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Lock _gate = new();
    private StreamWriter? _writer;
    private bool _disposed;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Close();
        }
    }

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            // Stamped inside the lock, so the lines of the file are in time order.
            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var entry = $"{timestamp} {level.ToString().ToUpperInvariant()} {category}: {message}{Environment.NewLine}";
            if (exception is not null)
                entry += $"{exception}{Environment.NewLine}";
            try
            {
                _writer ??= Open();
                var length = _writer.BaseStream.Length;
                if (length > 0 && length + Utf8.GetByteCount(entry) > maxBytes)
                    Rotate();
                _writer.Write(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next line tries to open the file again.
                Close();
            }
        }
    }

    private StreamWriter Open()
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        return new StreamWriter(stream, Utf8) { AutoFlush = true };
    }

    private void Rotate()
    {
        Close();
        try
        {
            File.Move(path, path + ".1", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Someone holds one of the files: keep appending to the current one.
        }
        _writer = Open();
    }

    private void Close()
    {
        var writer = _writer;
        _writer = null;
        try
        {
            writer?.Dispose();
        }
        catch (IOException)
        {
            // Nothing left to do with a file that cannot be flushed.
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                provider.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}

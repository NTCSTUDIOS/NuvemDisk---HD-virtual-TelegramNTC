using System.Text;
using NuvemDisk.Core.Interfaces;

namespace NuvemDisk.Security;

public sealed class SafeLogger : ISafeLogger, IDisposable
{
    private readonly object _writeLock = new();
    private readonly string _logDir;

    public event EventHandler<string>? LogWritten;
    public string LogFilePath => Path.Combine(_logDir, $"nuvemdisk-{DateTime.Now:yyyyMMdd}.log");

    public SafeLogger(string? logDirectory = null)
    {
        _logDir = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NuvemDisk", "Logs");
        Directory.CreateDirectory(_logDir);
    }

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warn(string category, string message) => Write("WARN", category, message);

    public void Error(string category, string message, Exception? ex = null)
    {
        var full = ex == null
            ? message
            : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", category, full);
    }

    private void Write(string level, string category, string message)
    {
        var sanitized = LogSanitizer.Sanitize(message);
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {sanitized}";

        try
        {
            lock (_writeLock)
            {
                File.AppendAllText(LogFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Never crash application due to logging I/O error
        }

        LogWritten?.Invoke(this, line);
    }

    public void Dispose()
    {
    }
}

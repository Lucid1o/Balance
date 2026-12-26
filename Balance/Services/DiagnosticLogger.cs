using System.IO;
using System.Text;

namespace Balance.Services;

/// <summary>
/// Lightweight local diagnostic log (%LOCALAPPDATA%\Balance\balance-debug.log).
/// Rotates at 1 MB so it never fills disk. Zero audio samples logged, zero uploads.
/// </summary>
public sealed class DiagnosticLogger
{
    private readonly string _logPath;
    private readonly object _lock = new();
    private long _lastWriteMs;

    public string LogPath => _logPath;

    public DiagnosticLogger()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Balance");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "balance-debug.log");
    }

    public void LogEvent(string message)
    {
        WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] EVENT {message}");
    }

    public void LogSnapshotIfDue(long nowMs, IEnumerable<string> sourceLines)
    {
        if (nowMs - _lastWriteMs < 1000)
            return;
        _lastWriteMs = nowMs;

        var sb = new StringBuilder();
        sb.AppendLine($"[{DateTime.Now:HH:mm:ss.fff}] SNAPSHOT");
        foreach (var line in sourceLines)
            sb.AppendLine("  " + line);

        WriteRaw(sb.ToString());
    }

    private void WriteLine(string line) => WriteRaw(line + Environment.NewLine);

    private void WriteRaw(string text)
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 1_048_576)
                {
                    var old = _logPath + ".old";
                    File.Move(_logPath, old, overwrite: true);
                }
                File.AppendAllText(_logPath, text);
            }
            catch
            {
                // Logging must never crash audio engine.
            }
        }
    }
}

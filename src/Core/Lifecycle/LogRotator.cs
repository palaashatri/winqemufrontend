using System.Text;
using System.Text.RegularExpressions;

namespace WinQemu.Core.Lifecycle;

/// <summary>
/// Bounded per-VM log writer with automatic file rotation and sensitive data redaction (§50).
/// </summary>
public sealed partial class LogRotator : IDisposable
{
    private readonly string _logFilePath;
    private readonly long _maxBytesPerFile;
    private readonly int _maxRotatedFiles;
    private readonly Lock _sync = new();
    private StreamWriter? _writer;
    private long _currentLength;
    private bool _writerDisabled;
    private int _suppressedLogFailures;

    public LogRotator(string logFilePath, int maxFileSizeMiB = 10, int maxRotatedFiles = 5)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logFilePath);
        _logFilePath = Path.GetFullPath(logFilePath);
        _maxBytesPerFile = Math.Max(64 * 1024L, maxFileSizeMiB * 1024L * 1024L);
        _maxRotatedFiles = Math.Max(1, maxRotatedFiles);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_logFilePath)!);
            OpenWriter();
        }
        catch
        {
            _writer = null;
            _writerDisabled = true;
            Interlocked.Increment(ref _suppressedLogFailures);
        }
    }

    public string LogFilePath => _logFilePath;

    public int SuppressedLogFailures => Volatile.Read(ref _suppressedLogFailures);

    public void AppendLine(string category, string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        string line;
        try
        {
            var sanitized = RedactSecrets(message);
            line = $"[{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss.fff} UTC] [{category}] {sanitized}";
        }
        catch
        {
            Interlocked.Increment(ref _suppressedLogFailures);
            return;
        }

        lock (_sync)
        {
            if (_writerDisabled || _writer is null)
            {
                Interlocked.Increment(ref _suppressedLogFailures);
                return;
            }

            try
            {
                var byteCount = Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
                if (_currentLength + byteCount > _maxBytesPerFile)
                {
                    RotateLocked();
                }

                if (_writerDisabled || _writer is null)
                {
                    Interlocked.Increment(ref _suppressedLogFailures);
                    return;
                }

                _writer.WriteLine(line);
                _writer.Flush();
                _currentLength += byteCount;
            }
            catch
            {
                Interlocked.Increment(ref _suppressedLogFailures);
                _writerDisabled = true;
                try { _writer?.Dispose(); } catch { }
                _writer = null;
            }
        }
    }

    public string ReadRecentTail(int maxLines = 300)
    {
        lock (_sync)
        {
            _writer?.Flush();
            if (!File.Exists(_logFilePath))
            {
                return string.Empty;
            }

            using var fs = new FileStream(_logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = new Queue<string>(maxLines);
            while (reader.ReadLine() is { } line)
            {
                if (lines.Count >= maxLines)
                {
                    lines.Dequeue();
                }
                lines.Enqueue(line);
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public static string RedactSecrets(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = JsonPasswordRegex().Replace(text, "\"password\":\"[REDACTED]\"");
        // Heuristic for QEMU secret objects: a secret-object token carries data=<value>.
        // When the line mentions "secret", redact data= values on that line.
        if (result.IndexOf("secret", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            result = SecretDataRegex().Replace(result, "data=[REDACTED]");
        }

        result = AuthSchemeRegex().Replace(result, "$1 [REDACTED]");
        // Always replace the complete captured value: a value that merely
        // *contains* the marker (password="[REDACTED]actual-secret") is still
        // a secret and must not be preserved.
        result = PasswordRegex().Replace(result, "$1=[REDACTED]");
        result = TokenRegex().Replace(result, "$1=[REDACTED]");
        return result;
    }

    private void OpenWriter()
    {
        var fs = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _currentLength = fs.Length;
        _writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private void RotateLocked()
    {
        _writer?.Dispose();
        _writer = null;

        try
        {
            var oldest = $"{_logFilePath}.{_maxRotatedFiles}";
            if (File.Exists(oldest))
            {
                File.Delete(oldest);
            }

            for (var i = _maxRotatedFiles - 1; i >= 1; i--)
            {
                var src = $"{_logFilePath}.{i}";
                var dst = $"{_logFilePath}.{i + 1}";
                if (File.Exists(src))
                {
                    File.Move(src, dst, overwrite: true);
                }
            }

            if (File.Exists(_logFilePath))
            {
                File.Move(_logFilePath, $"{_logFilePath}.1", overwrite: true);
            }
        }
        catch
        {
        }

        try
        {
            OpenWriter();
        }
        catch
        {
            _writer = null;
            _writerDisabled = true;
            Interlocked.Increment(ref _suppressedLogFailures);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }

    [GeneratedRegex(@"(?i)(password|passwd|secret|passphrase|credential)[""']?\s*[:=]\s*(""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|[^\s""']+)")]
    private static partial Regex PasswordRegex();

    [GeneratedRegex(@"(?i)(token|apikey|api_key|authorization|bearer)[""']?\s*[:=]\s*(""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|[^\s""']+)")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=\-]{8,}")]
    private static partial Regex AuthSchemeRegex();

    [GeneratedRegex("(?i)\"password\"\\s*:\\s*\"(?:\\\\.|[^\"\\\\])*\"")]
    private static partial Regex JsonPasswordRegex();

    [GeneratedRegex(@"(?i)data=([^,\s\]]+)")]
    private static partial Regex SecretDataRegex();
}

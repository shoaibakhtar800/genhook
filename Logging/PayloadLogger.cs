using System.Text;
using System.Threading.Channels;

namespace GenHook.Logging;

public sealed class PayloadLogger : IAsyncDisposable
{
    private const int QueueCapacity = 1024;
    private const string RedactedValue = "[REDACTED]";

    private static readonly string[] SensitiveHeaderKeywords =
    [
        "authorization",
        "cookie",
        "secret",
        "token",
        "api-key",
        "apikey",
        "signature",
        "password",
        "credential"
    ];

    private readonly bool _redactHeaders;
    private readonly Channel<string> _channel;
    private readonly StreamWriter? _fileWriter;
    private readonly Task _writerTask;
    private long _droppedCount;
    private int _disposed;

    public PayloadLogger(string? logFilePath, bool redactHeaders = true)
    {
        _redactHeaders = redactHeaders;

        if (!string.IsNullOrWhiteSpace(logFilePath))
        {
            var directory = Path.GetDirectoryName(logFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var options = new FileStreamOptions
            {
                Mode = FileMode.Append,
                Access = FileAccess.Write,
                Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };

            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            var stream = new FileStream(logFilePath, options);
            _fileWriter = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        _writerTask = Task.Run(ProcessQueueAsync);
    }

    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    public string Log(
        string method,
        string path,
        IEnumerable<KeyValuePair<string, string>> headers,
        string body)
    {
        var eventId = Guid.NewGuid().ToString("N")[..12];
        var timestamp = DateTimeOffset.UtcNow.ToString("O");

        var sb = new StringBuilder(Math.Min(body.Length + 256, 8192));
        sb.AppendLine($"=== Webhook [{eventId}] @ {timestamp} ===");
        sb.Append(SanitizeSingleLine(method))
          .Append(' ')
          .AppendLine(SanitizeSingleLine(path));

        foreach (var header in headers)
        {
            var name = SanitizeSingleLine(header.Key);
            var value = _redactHeaders && IsSensitiveHeader(header.Key)
                ? RedactedValue
                : SanitizeSingleLine(header.Value);

            sb.Append("  ")
              .Append(name)
              .Append(": ")
              .AppendLine(value);
        }

        sb.AppendLine("Body:");
        sb.AppendLine(body.Length == 0 ? "<empty>" : SanitizeBody(body));
        sb.AppendLine("============================================");

        if (!_channel.Writer.TryWrite(sb.ToString()))
        {
            Interlocked.Increment(ref _droppedCount);
        }

        return eventId;
    }

    private async Task ProcessQueueAsync()
    {
        var reader = _channel.Reader;

        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var entry))
                {
                    Console.WriteLine(entry);

                    if (_fileWriter is not null)
                    {
                        try
                        {
                            await _fileWriter.WriteLineAsync(entry).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[genhook] Failed to write log file: {ex.Message}");
                        }
                    }
                }

                if (_fileWriter is not null)
                {
                    try
                    {
                        await _fileWriter.FlushAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[genhook] Failed to flush log file: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private static bool IsSensitiveHeader(string headerName)
    {
        foreach (var keyword in SensitiveHeaderKeywords)
        {
            if (headerName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string SanitizeSingleLine(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var needsSanitize = false;
        foreach (var c in value)
        {
            if (char.IsControl(c))
            {
                needsSanitize = true;
                break;
            }
        }

        if (!needsSanitize)
            return value; // Fast path: zero allocation when clean

        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    sb.Append(char.IsControl(c) ? $"\\x{(int)c:x2}" : c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string SanitizeBody(string body)
    {
        var needsSanitize = false;
        foreach (var c in body)
        {
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
            {
                needsSanitize = true;
                break;
            }
        }

        if (!needsSanitize)
            return body; // Fast path: zero allocation when clean

        var sb = new StringBuilder(body.Length);
        foreach (var c in body)
        {
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
                sb.Append($"\\x{(int)c:x2}");
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _channel.Writer.TryComplete();
        await _writerTask.ConfigureAwait(false);

        if (_fileWriter is not null)
        {
            await _fileWriter.FlushAsync().ConfigureAwait(false);
            await _fileWriter.DisposeAsync().ConfigureAwait(false);
        }
    }
}
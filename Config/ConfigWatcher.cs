using System.Text.Json;

namespace GenHook.Config;

/// <summary>
/// Watches the JSON config file and triggers debounced hot-reloads of mock routes.
/// Keeps the last known good configuration if a save produces invalid JSON or schema errors.
/// </summary>
public sealed class ConfigWatcher : IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(250);

    private readonly string _fullPath;
    private readonly CompiledConfig _initialConfig;
    private readonly Action<CompiledConfig> _onReload;
    private readonly FileSystemWatcher _watcher;
    private readonly Lock _lock = new();
    private Timer? _debounceTimer;
    private int _disposed;

    public ConfigWatcher(string configPath, CompiledConfig initialConfig, Action<CompiledConfig> onReload)
    {
        _fullPath = Path.GetFullPath(configPath);
        _initialConfig = initialConfig;
        _onReload = onReload;

        var directory = Path.GetDirectoryName(_fullPath)
            ?? throw new InvalidOperationException($"Cannot determine directory for config file: {_fullPath}");
        var fileName = Path.GetFileName(_fullPath);

        _watcher = new FileSystemWatcher(directory, fileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        _watcher.Changed += OnFileChanged;
        _watcher.Created += OnFileChanged;
        _watcher.Renamed += OnFileChanged;
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_lock)
        {
            _debounceTimer ??= new Timer(ReloadCallback, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _debounceTimer.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void ReloadCallback(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        CompiledConfig updated;
        try
        {
            updated = LoadWithRetry(_fullPath);
        }
        catch (Exception ex) when (ex is IOException
            or InvalidOperationException
            or JsonException
            or FileNotFoundException
            or ArgumentException)
        {
            Console.Error.WriteLine($"[genhook] Reload skipped (keeping previous routes): {ex.Message}");
            return;
        }

        _onReload(updated);
        Console.WriteLine($"[genhook] Reloaded {updated.Routes.Count} mock route(s) from {_fullPath}");

        if (updated.Port != _initialConfig.Port
            || updated.WebhookPath != _initialConfig.WebhookPath
            || updated.WebhookAllowHeader != _initialConfig.WebhookAllowHeader
            || updated.LogFilePath != _initialConfig.LogFilePath
            || updated.MaxBodyBytes != _initialConfig.MaxBodyBytes
            || updated.RedactHeaders != _initialConfig.RedactHeaders)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("[genhook] Note: Server-level settings (port, webhookPath, webhookMethods, logFile, maxBodyBytes, redactHeaders) require a restart to take effect.");
            Console.ResetColor();
        }
    }

    private static CompiledConfig LoadWithRetry(string path)
    {
        try
        {
            return MockConfigLoader.Load(path);
        }
        catch (IOException)
        {
            // Brief retry in case the editor still holds a write lock.
            Thread.Sleep(100);
            return MockConfigLoader.Load(path);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _watcher.EnableRaisingEvents = false;
        _watcher.Changed -= OnFileChanged;
        _watcher.Created -= OnFileChanged;
        _watcher.Renamed -= OnFileChanged;
        _watcher.Dispose();

        lock (_lock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
    }
}

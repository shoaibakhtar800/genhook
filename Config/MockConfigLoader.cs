using System.Text;
using System.Text.Json;

namespace GenHook.Config;

public static class MockConfigLoader
{
    private const long MaxConfigFileBytes = 5 * 1024 * 1024; // 5 MB safety cap
    private const int MaxDelayMs = 30_000; // 30 s safety cap per mock route

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = false
    };

    private static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"
    };

    private static readonly HashSet<string> DisallowedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length",
        "Transfer-Encoding",
        "Host",
        "Connection",
        "Content-Type"
    };

    public static CompiledConfig Load(string configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            throw new ArgumentException("Config path cannot be empty.", nameof(configPath));

        var fullPath = Path.GetFullPath(configPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Config file not found: {fullPath}");

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length > MaxConfigFileBytes)
            throw new InvalidOperationException(
                $"Config file exceeds safety limit of {MaxConfigFileBytes / (1024 * 1024)} MB.");

        // ReadWrite share avoids locking errors when editors save the file during --watch reloads.
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var json = reader.ReadToEnd();

        var raw = JsonSerializer.Deserialize<MockServerConfig>(json, JsonOptions)
            ?? throw new InvalidOperationException("Config file is empty or invalid JSON.");

        return Compile(raw);
    }

    public static CompiledConfig Compile(MockServerConfig raw)
    {
        if (raw.Port is < 1 or > 65535)
            throw new InvalidOperationException($"Invalid port: {raw.Port}. Must be between 1 and 65535.");

        if (raw.MaxBodyBytes is < 1024 or > 50 * 1024 * 1024)
            throw new InvalidOperationException("maxBodyBytes must be between 1 KB and 50 MB.");

        var webhookPath = NormalizeSegmentPath(raw.WebhookPath);
        if (webhookPath == "/")
            throw new InvalidOperationException("webhookPath cannot be root '/'. Use a segment like 'webhook'.");

        var webhookMethods = ValidateWebhookMethods(raw.WebhookMethods);
        var webhookAllowHeader = string.Join(", ", webhookMethods.Order(StringComparer.Ordinal));

        string? logFilePath = null;
        if (!string.IsNullOrWhiteSpace(raw.LogFile))
        {
            if (raw.LogFile.IndexOf('\0') >= 0)
                throw new InvalidOperationException("logFile contains invalid characters.");

            logFilePath = Path.GetFullPath(raw.LogFile);
        }

        var routes = new Dictionary<RouteKey, CompiledMockRoute>(raw.Routes.Count);

        foreach (var route in raw.Routes)
        {
            var method = (route.Method ?? "").Trim().ToUpperInvariant();
            if (!AllowedMethods.Contains(method))
                throw new InvalidOperationException($"Unsupported HTTP method: '{route.Method}'.");

            if (route.StatusCode is < 100 or > 599)
                throw new InvalidOperationException($"Invalid statusCode: {route.StatusCode} for {method} {route.Path}.");

            if (route.DelayMs is < 0 or > MaxDelayMs)
                throw new InvalidOperationException($"Invalid delayMs: {route.DelayMs} for {method} {route.Path}. Must be between 0 and {MaxDelayMs}.");

            var contentType = (route.ContentType ?? "").Trim();
            if (string.IsNullOrEmpty(contentType) || HasControlChars(contentType))
                throw new InvalidOperationException($"Invalid contentType for {method} {route.Path}.");

            var path = NormalizeRoutePath(route.Path);
            var key = new RouteKey(method, path);

            if (routes.ContainsKey(key))
                throw new InvalidOperationException($"Duplicate route defined: {method} {path}.");

            var headers = ValidateHeaders(route.Headers, method, path);

            var bodyText = route.Body.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null => string.Empty,
                JsonValueKind.String => route.Body.GetString() ?? string.Empty,
                _ => route.Body.GetRawText()
            };

            routes[key] = new CompiledMockRoute(
                method,
                path,
                route.StatusCode,
                contentType,
                route.DelayMs,
                headers,
                Encoding.UTF8.GetBytes(bodyText));
        }

        return new CompiledConfig(
            (ushort)raw.Port,
            webhookPath.TrimStart('/'), // GenHTTP Layout.Add expects segment without leading '/'
            webhookMethods,
            webhookAllowHeader,
            logFilePath,
            raw.MaxBodyBytes,
            raw.RedactHeaders,
            routes);
    }

    public static string NormalizeRoutePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new InvalidOperationException("Route path cannot be empty.");

        var trimmed = rawPath.Trim();

        if (trimmed.Contains('\0') || trimmed.Contains('?') || trimmed.Contains('#') || trimmed.Contains('\\'))
            throw new InvalidOperationException($"Invalid characters in path: '{rawPath}'.");

        if (trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s == ".."))
            throw new InvalidOperationException($"Path traversal is not allowed: '{rawPath}'.");

        var normalized = "/" + string.Join('/', trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries));
        return normalized;
    }

    private static HashSet<string> ValidateWebhookMethods(List<string>? rawMethods)
    {
        if (rawMethods is null)
            return new HashSet<string>(StringComparer.Ordinal) { "POST" };

        if (rawMethods.Count == 0)
            throw new InvalidOperationException("webhookMethods cannot be empty. Specify at least one method (e.g. [\"POST\"]).");

        var result = new HashSet<string>(rawMethods.Count, StringComparer.Ordinal);
        foreach (var rawMethod in rawMethods)
        {
            var method = (rawMethod ?? "").Trim().ToUpperInvariant();
            if (!AllowedMethods.Contains(method))
                throw new InvalidOperationException($"Unsupported HTTP method in webhookMethods: '{rawMethod}'.");

            result.Add(method);
        }

        return result;
    }

    private static KeyValuePair<string, string>[] ValidateHeaders(
        Dictionary<string, string>? rawHeaders,
        string method,
        string path)
    {
        if (rawHeaders is null || rawHeaders.Count == 0)
            return [];

        var result = new List<KeyValuePair<string, string>>(rawHeaders.Count);
        foreach (var (rawName, rawValue) in rawHeaders)
        {
            var name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name) || name.Contains(':') || HasControlChars(name) || name.Any(char.IsWhiteSpace))
                throw new InvalidOperationException($"Invalid response header name '{rawName}' for {method} {path}.");

            if (DisallowedResponseHeaders.Contains(name))
                throw new InvalidOperationException($"Header '{name}' is managed automatically and cannot be overridden on {method} {path}.");

            var value = rawValue ?? string.Empty;
            if (HasControlChars(value))
                throw new InvalidOperationException($"Invalid control character in response header '{name}' for {method} {path}.");

            result.Add(new KeyValuePair<string, string>(name, value));
        }

        return [.. result];
    }

    private static string NormalizeSegmentPath(string? rawPath)
    {
        var normalized = NormalizeRoutePath(rawPath);
        if (normalized.TrimStart('/').Contains('/'))
            throw new InvalidOperationException($"webhookPath must be a single segment (e.g. 'webhook'), got '{rawPath}'.");

        return normalized;
    }

    private static bool HasControlChars(string value)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c))
                return true;
        }
        return false;
    }
}

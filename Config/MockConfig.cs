using System.Text.Json;

namespace GenHook.Config;

public sealed class MockServerConfig
{
    public int Port { get; init; } = 8080;
    public string WebhookPath { get; init; } = "webhook";
    public List<string>? WebhookMethods { get; init; }
    public string? LogFile { get; init; }
    public int MaxBodyBytes { get; init; } = 1_048_576; // 1 MB default limit
    public bool RedactHeaders { get; init; } = true;
    public List<MockRoute> Routes { get; init; } = [];
}

public sealed class MockRoute
{
    public string Method { get; init; } = "GET";
    public string Path { get; init; } = "/";
    public int StatusCode { get; init; } = 200;
    public string ContentType { get; init; } = "application/json";
    public int DelayMs { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public JsonElement Body { get; init; }
}

/// <summary>
/// Fast, immutable lookup key (no string concat allocation per request).
/// </summary>
public readonly record struct RouteKey(string Method, string Path);

/// <summary>
/// Pre-validated, pre-encoded route ready for zero-serialization serving.
/// </summary>
public sealed record CompiledMockRoute(
    string Method,
    string Path,
    int StatusCode,
    string ContentType,
    int DelayMs,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    byte[] BodyBytes);

/// <summary>
/// Runtime-ready configuration produced by MockConfigLoader.
/// </summary>
public sealed record CompiledConfig(
    ushort Port,
    string WebhookPath,
    IReadOnlySet<string> WebhookMethods,
    string WebhookAllowHeader,
    string? LogFilePath,
    int MaxBodyBytes,
    bool RedactHeaders,
    IReadOnlyDictionary<RouteKey, CompiledMockRoute> Routes);

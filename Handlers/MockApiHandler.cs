using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;
using GenHook.Config;

using ByteArrayContent = GenHTTP.Modules.IO.Streaming.ByteArrayContent;

namespace GenHook.Handlers;

public sealed class MockApiHandler : IHandler
{
    private static readonly byte[] InvalidPathJson =
        "{\"error\":\"Invalid request path\"}"u8.ToArray();

    private volatile Dictionary<RouteKey, PreparedMock> _routes;

    private readonly record struct PreparedMock(
        ResponseStatus Status,
        ContentType ContentType,
        int DelayMs,
        IReadOnlyList<KeyValuePair<string, string>> Headers,
        byte[] BodyBytes);

    public MockApiHandler(CompiledConfig config)
    {
        _routes = BuildRouteMap(config);
    }

    /// <summary>
    /// Atomically replaces all mock routes without locking active requests.
    /// </summary>
    public void UpdateRoutes(CompiledConfig config)
    {
        _routes = BuildRouteMap(config);
    }

    public ValueTask PrepareAsync(IServer server) => ValueTask.CompletedTask;

    public ValueTask<IResponse?> HandleAsync(IRequest request)
    {
        var method = MapMethod(request.Header.Method);
        if (method is null)
            return ValueTask.FromResult<IResponse?>(null);

        var rawPath = request.Header.Target.AsString(decode: true, remainingOnly: false);
        string normalizedPath;

        try
        {
            normalizedPath = MockConfigLoader.NormalizeRoutePath(rawPath);
        }
        catch (InvalidOperationException)
        {
            var badRequest = request.Respond()
                .Status(ResponseStatus.BadRequest)
                .Content(ByteArrayContent.Rent(InvalidPathJson, ContentType.ApplicationJson, null))
                .Build();

            return ValueTask.FromResult<IResponse?>(badRequest);
        }

        if (!_routes.TryGetValue(new RouteKey(method, normalizedPath), out var mock))
            return ValueTask.FromResult<IResponse?>(null); // Handled as clean JSON 404

        // Fast path: zero async state-machine allocation when no delay is configured.
        if (mock.DelayMs <= 0)
            return ValueTask.FromResult<IResponse?>(BuildResponse(request, mock));

        return HandleDelayedAsync(request, mock);
    }

    private static async ValueTask<IResponse?> HandleDelayedAsync(IRequest request, PreparedMock mock)
    {
        await Task.Delay(mock.DelayMs).ConfigureAwait(false);
        return BuildResponse(request, mock);
    }

    private static IResponse BuildResponse(IRequest request, PreparedMock mock)
    {
        var builder = request.Respond()
            .Status(mock.Status)
            .Content(ByteArrayContent.Rent(mock.BodyBytes, mock.ContentType, null));

        foreach (var header in mock.Headers)
        {
            builder.Header(header.Key, header.Value);
        }

        return builder.Build();
    }

    private static Dictionary<RouteKey, PreparedMock> BuildRouteMap(CompiledConfig config)
    {
        var map = new Dictionary<RouteKey, PreparedMock>(config.Routes.Count);

        foreach (var (key, route) in config.Routes)
        {
            map[key] = new PreparedMock(
                (ResponseStatus)route.StatusCode,
                new ContentType(route.ContentType),
                route.DelayMs,
                route.Headers,
                route.BodyBytes);
        }

        return map;
    }

    private static string? MapMethod(RequestMethod method)
    {
        if (method == RequestMethod.Get) return "GET";
        if (method == RequestMethod.Post) return "POST";
        if (method == RequestMethod.Put) return "PUT";
        if (method == RequestMethod.Patch) return "PATCH";
        if (method == RequestMethod.Delete) return "DELETE";
        if (method == RequestMethod.Head) return "HEAD";
        if (method == RequestMethod.Options) return "OPTIONS";
        return null;
    }
}

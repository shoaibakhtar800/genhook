using System.Buffers;
using System.Text;
using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;
using GenHook.Logging;

using ByteArrayContent = GenHTTP.Modules.IO.Streaming.ByteArrayContent;
using StringContent = GenHTTP.Modules.IO.Strings.StringContent;

namespace GenHook.Handlers;

public sealed class WebhookHandler(
    PayloadLogger logger,
    int maxBodyBytes,
    IReadOnlySet<string> allowedMethods,
    string allowHeader) : IHandler
{
    private static readonly byte[] MethodNotAllowedJson =
        "{\"error\":\"Method not allowed on webhook endpoint\"}"u8.ToArray();

    private static readonly byte[] PayloadTooLargeJson =
        "{\"error\":\"Payload exceeds configured size limit\"}"u8.ToArray();

    public ValueTask PrepareAsync(IServer server) => ValueTask.CompletedTask;

    public async ValueTask<IResponse?> HandleAsync(IRequest request)
    {
        var method = MapMethod(request.Header.Method);
        if (method is null || !allowedMethods.Contains(method))
        {
            return request.Respond()
                .Status((ResponseStatus)405)
                .Header("Allow", allowHeader)
                .Content(ByteArrayContent.Rent(
                    MethodNotAllowedJson,
                    ContentType.ApplicationJson,
                    null))
                .Build();
        }

        // Snapshot metadata BEFORE reading body
        var path = request.Header.Target.AsString(decode: true, remainingOnly: false);
        var headerCount = request.Header.Headers.Count;
        var headers = new List<KeyValuePair<string, string>>(headerCount);

        for (var i = 0; i < headerCount; i++)
        {
            var entry = request.Header.Headers.GetStringEntry(i);
            headers.Add(new KeyValuePair<string, string>(
                entry.Key.ToString(),
                entry.Value.ToString()));
        }

        var (bodyBytes, tooLarge) = await ReadBodyBoundedAsync(request, maxBodyBytes)
            .ConfigureAwait(false);

        if (tooLarge)
        {
            return request.Respond()
                .Status((ResponseStatus)413)
                .Content(ByteArrayContent.Rent(
                    PayloadTooLargeJson,
                    ContentType.ApplicationJson,
                    null))
                .Build();
        }

        var payloadText = bodyBytes.Length == 0
            ? string.Empty
            : Encoding.UTF8.GetString(bodyBytes);

        var eventId = logger.Log(method, path, headers, payloadText);

        var ackJson = $"{{\"received\":true,\"eventId\":\"{eventId}\",\"bytes\":{bodyBytes.Length}}}";

        return request.Respond()
            .Status(ResponseStatus.Ok)
            .Content(StringContent.Rent(ackJson, ContentType.ApplicationJson))
            .Build();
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

    private static async Task<(byte[] Bytes, bool TooLarge)> ReadBodyBoundedAsync(
        IRequest request,
        int maxBytes)
    {
        if (!request.HasBody)
            return ([], false);

        var body = request.GetBody(HeaderAccess.Retain);
        if (body is null)
            return ([], false);

        await using var stream = body.AsStream();
        using var output = new MemoryStream(capacity: Math.Min(maxBytes, 4096));

        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            var totalRead = 0;

            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length))
                    .ConfigureAwait(false);

                if (read == 0)
                    break;

                totalRead += read;
                if (totalRead > maxBytes)
                    return ([], true);

                output.Write(buffer, 0, read);
            }

            return (output.ToArray(), false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

public sealed class WebhookHandlerBuilder(
    PayloadLogger logger,
    int maxBodyBytes,
    IReadOnlySet<string> allowedMethods,
    string allowHeader)
    : IHandlerBuilder<WebhookHandlerBuilder>
{
    private readonly List<IConcernBuilder> _concerns = [];

    public WebhookHandlerBuilder Add(IConcernBuilder concern)
    {
        _concerns.Add(concern);
        return this;
    }

    public IHandler Build() =>
        Concerns.Chain(_concerns, new WebhookHandler(logger, maxBodyBytes, allowedMethods, allowHeader));
}

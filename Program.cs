using System.Net;
using System.Text;
using System.Text.Json;
using GenHTTP.Api.Protocol;
using GenHTTP.Engine.Internal;
using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;
using GenHTTP.Modules.Practices;
using GenHook.Config;
using GenHook.Handlers;
using GenHook.Logging;
using ByteArrayContent = GenHTTP.Modules.IO.Streaming.ByteArrayContent;

var notFoundJson = "{\"error\":\"Not found\"}"u8.ToArray();

try
{
    if (args.Length > 0 && args[0] == "init")
        return HandleInitCommand(args[1..]);

    var cli = ParseArgs(args);
    if (cli.ShowHelp)
    {
        PrintHelp();
        return 0;
    }

    var config = MockConfigLoader.Load(cli.ConfigPath);

    var port = cli.Port ?? config.Port;
    var logFilePath = cli.LogFile is not null
        ? Path.GetFullPath(cli.LogFile)
        : config.LogFilePath;
    var redactHeaders = cli.NoRedact ? false : config.RedactHeaders;
    var bindAddress = cli.BindAddress;

    await using var logger = new PayloadLogger(logFilePath, redactHeaders);

    var mockHandler = new MockApiHandler(config);
    using var watcher = cli.Watch
        ? new ConfigWatcher(cli.ConfigPath, config, mockHandler.UpdateRoutes)
        : null;

    var securityHeaders = Concern.From(async (request, content) =>
    {
        var response = await content.HandleAsync(request).ConfigureAwait(false);

        var builder = response is not null
            ? response.Rebuild()
            : request.Respond()
                .Status(ResponseStatus.NotFound)
                .Content(ByteArrayContent.Rent(notFoundJson, ContentType.ApplicationJson, null));

        return builder
            .Header("X-Frame-Options", "DENY")
            .Header("Cache-Control", "no-store")
            .Header("Referrer-Policy", "no-referrer")
            .Build();
    });

    var app = Layout.Create()
        .Add(config.WebhookPath, new WebhookHandlerBuilder(logger, config.MaxBodyBytes, config.WebhookMethods, config.WebhookAllowHeader))
        .Add(mockHandler);

    var displayHost = bindAddress.Equals(IPAddress.Loopback)
        ? "127.0.0.1"
        : bindAddress.ToString();

    Console.WriteLine($"[genhook] Listening on http://{displayHost}:{port}");
    Console.WriteLine($"[genhook] Webhook endpoint : [{config.WebhookAllowHeader}] http://{displayHost}:{port}/{config.WebhookPath}");
    Console.WriteLine($"[genhook] Mock routes      : {config.Routes.Count}");
    Console.WriteLine($"[genhook] Hot-reload       : {(cli.Watch ? "ON" : "OFF")}");
    Console.WriteLine($"[genhook] Max body size    : {config.MaxBodyBytes / 1024} KB");
    Console.WriteLine($"[genhook] Header redaction : {(redactHeaders ? "ON" : "OFF")}");
    Console.WriteLine($"[genhook] Log file         : {logFilePath ?? "(console only)"}");

    if (IPAddress.Any.Equals(bindAddress) || IPAddress.IPv6Any.Equals(bindAddress))
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("[genhook] WARNING: Bound to all network interfaces! Only use on trusted networks.");
        Console.ResetColor();
    }

    Console.WriteLine("[genhook] Press Ctrl+C to stop.");

    await Host.Create()
        .Handler(app)
        .Bind(bindAddress, port)
        .Development(false)
        .Defaults(
            compression: false,
            decompression: false,
            secureUpgrade: false,
            strictTransport: false,
            clientCaching: false,
            rangeSupport: false,
            preventSniffing: true)
        .Add(securityHeaders)
        .RunAsync()
        .ConfigureAwait(false);

    if (logger.DroppedCount > 0)
    {
        Console.Error.WriteLine($"[genhook] Note: {logger.DroppedCount} webhook log(s) were dropped under load.");
    }

    return 0;
}
catch (Exception ex) when (ex is ArgumentException
    or FileNotFoundException
    or InvalidOperationException
    or JsonException)
{
    Console.Error.WriteLine($"[genhook] Error: {ex.Message}");
    return 1;
}

static int HandleInitCommand(string[] initArgs)
{
    var outputPath = "mocks.json";
    var force = false;

    for (var i = 0; i < initArgs.Length; i++)
    {
        var arg = initArgs[i];
        switch (arg)
        {
            case "-h" or "--help":
                Console.WriteLine("""
                    Usage:
                      genhook init [options]

                    Options:
                      -o, --output <path>   Output JSON config path (default: mocks.json)
                      -f, --force           Overwrite file if it already exists
                      -h, --help            Show help
                    """);
                return 0;

            case "-o" or "--output":
                outputPath = RequireValue(initArgs, ref i, arg);
                if (outputPath.Contains('\0'))
                    throw new ArgumentException("Output path contains invalid characters.");
                break;

            case "-f" or "--force":
                force = true;
                break;

            default:
                throw new ArgumentException($"Unknown init option '{arg}'. Run 'genhook init --help' for usage.");
        }
    }

    var fullPath = Path.GetFullPath(outputPath);
    if (File.Exists(fullPath) && !force)
    {
        Console.Error.WriteLine($"[genhook] File already exists: {fullPath} (use --force to overwrite).");
        return 1;
    }

    var directory = Path.GetDirectoryName(fullPath);
    if (!string.IsNullOrEmpty(directory))
    {
        Directory.CreateDirectory(directory);
    }

    const string template = """
        {
          "port": 8080,
          "webhookPath": "webhook",
          "webhookMethods": ["POST"],
          "logFile": "webhooks.log",
          "maxBodyBytes": 1048576,
          "redactHeaders": true,
          "routes": [
            {
              "method": "GET",
              "path": "/api/users",
              "statusCode": 200,
              "contentType": "application/json",
              "body": [
                { "id": 1, "name": "Aarav" },
                { "id": 2, "name": "Meera" }
              ]
            },
            {
              "method": "POST",
              "path": "/api/orders",
              "statusCode": 201,
              "contentType": "application/json",
              "headers": {
                "Location": "/api/orders/ORD-101"
              },
              "body": { "status": "created", "orderId": "ORD-101" }
            },
            {
              "method": "GET",
              "path": "/api/slow",
              "statusCode": 200,
              "contentType": "application/json",
              "delayMs": 1500,
              "body": { "ok": true, "note": "Simulated latency" }
            }
          ]
        }
        """;

    File.WriteAllText(fullPath, template + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    Console.WriteLine($"[genhook] Created starter config: {fullPath}");
    Console.WriteLine($"[genhook] Start server with: genhook --config \"{outputPath}\" --watch");
    return 0;
}

static CliOptions ParseArgs(string[] rawArgs)
{
    var configPath = "mocks.json";
    ushort? port = null;
    string? logFile = null;
    var bindAddress = IPAddress.Loopback;
    var noRedact = false;
    var watch = false;
    var showHelp = false;

    for (var i = 0; i < rawArgs.Length; i++)
    {
        var arg = rawArgs[i];
        switch (arg)
        {
            case "-h" or "--help":
                showHelp = true;
                break;

            case "-c" or "--config":
                configPath = RequireValue(rawArgs, ref i, arg);
                break;

            case "-p" or "--port":
                var rawPort = RequireValue(rawArgs, ref i, arg);
                if (!ushort.TryParse(rawPort, out var parsedPort) || parsedPort == 0)
                    throw new ArgumentException($"Invalid port '{rawPort}'. Must be between 1 and 65535.");
                port = parsedPort;
                break;

            case "-l" or "--log-file":
                logFile = RequireValue(rawArgs, ref i, arg);
                if (logFile.Contains('\0'))
                    throw new ArgumentException("Log file path contains invalid characters.");
                break;

            case "--host":
                var rawHost = RequireValue(rawArgs, ref i, arg);
                if (!IPAddress.TryParse(rawHost, out var parsedIp))
                    throw new ArgumentException($"Invalid IP address '{rawHost}'. Example: 127.0.0.1");
                bindAddress = parsedIp;
                break;

            case "-w" or "--watch":
                watch = true;
                break;

            case "--no-redact":
                noRedact = true;
                break;

            default:
                throw new ArgumentException($"Unknown option '{arg}'. Run with --help for usage.");
        }
    }

    return new CliOptions(configPath, port, logFile, bindAddress, noRedact, watch, showHelp);
}

static string RequireValue(string[] rawArgs, ref int index, string flag)
{
    if (index + 1 >= rawArgs.Length)
        throw new ArgumentException($"Option '{flag}' requires a value.");

    index++;
    return rawArgs[index];
}

static void PrintHelp()
{
    Console.WriteLine("""
        genhook - Local webhook receiver & JSON-configured mock API server

        Usage:
          genhook init [--output <path>] [--force]
          genhook [options]

        Commands:
          init                    Generate a starter mocks.json configuration file

        Options:
          -c, --config <path>     Path to JSON mock config file (default: mocks.json)
          -p, --port <1-65535>    Override server port
          -l, --log-file <path>   Append incoming webhooks to a log file
          -w, --watch             Hot-reload mock routes when config file changes
              --host <ip>         IP address to bind (default: 127.0.0.1)
              --no-redact         Disable sensitive header redaction in logs
          -h, --help              Show this help message
        """);
}

sealed record CliOptions(
    string ConfigPath,
    ushort? Port,
    string? LogFile,
    IPAddress BindAddress,
    bool NoRedact,
    bool Watch,
    bool ShowHelp);

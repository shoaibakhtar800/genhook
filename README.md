# GenHook

A lightweight local **mock API server** and **webhook debugger** for .NET developers, powered by **GenHTTP**.

Run one command on your laptop to fake any HTTP endpoint from a JSON file and inspect incoming `POST` webhooks locally—no extra project, Docker container, or third-party cloud tool required.

## When should you use GenHook?

- **Debugging webhooks (Stripe, Razorpay, GitHub, Slack, etc.)**: Point your webhook sender (via tunnel or local service) at `http://127.0.0.1:8080/webhook/...`. GenHook replies `200 OK` immediately and prints/logs the exact headers and payload locally while keeping secrets redacted.
- **Unblocking frontend or mobile work**: Backend API not ready yet, flaky, or rate-limited? Put the expected JSON responses in `mocks.json` and keep building.
- **Testing one service in isolation**: Simulate another microservice's responses—including slow latency (`delayMs`) or error status codes (`401`, `429`, `500`)—without spinning up the real service.

## Quick Start

### 1. Install

```bash
dotnet tool install --global GenHook
```

### 2. Create a starter config

In your project folder, run:

```bash
genhook init
```

This creates a ready-to-edit `mocks.json` file.

### 3. Start the server

```bash
genhook --watch
```

With `--watch`, editing and saving `mocks.json` updates your mock routes automatically without restarting.

### 4. Try it out

```bash
# Mock GET response
curl http://127.0.0.1:8080/api/users

# Simulated slow API (1.5s delay)
curl http://127.0.0.1:8080/api/slow

# Webhook receiver (any sub-path works automatically)
curl -X POST http://127.0.0.1:8080/webhook/stripe \
  -H "Authorization: Bearer secret-token" \
  -H "Content-Type: application/json" \
  -d '{"event":"payment.succeeded"}'
```

Your webhook headers and body appear in the console and in `webhooks.log`, with `Authorization` masked as `[REDACTED]`.

## Adding Your Own Endpoints

You do not need to write any C# code. Just open `mocks.json` and add a new object inside `routes`:

```json
{
  "method": "GET",
  "path": "/api/payment/status",
  "statusCode": 401,
  "contentType": "application/json",
  "headers": {
    "WWW-Authenticate": "Bearer"
  },
  "body": { "error": "Token expired" }
}
```

Save the file and the new endpoint is live immediately (when running with `--watch`).

- Optional fields per route: `delayMs` (`0`–`30000` ms) and `headers`.
- For webhooks, no route entry is needed—any matching request to `/<webhookPath>` or `/<webhookPath>/<anything>` is captured automatically. By default only `POST` is accepted; customize `"webhookMethods"` in `mocks.json` (e.g. `["GET", "POST", "PUT"]`) to allow other methods.

## Options

| Command / Option | Description |
|---|---|
| `genhook init [-o <path>] [-f]` | Create a starter `mocks.json` file (won't overwrite without `-f`) |
| `-c, --config <path>` | Path to your JSON config file (default: `mocks.json`) |
| `-p, --port <1-65535>` | Override the port from config |
| `-l, --log-file <path>` | Append captured webhooks to a file |
| `-w, --watch` | Reload mock routes automatically when the config file changes |
| `--host <ip>` | Bind IP address (default: `127.0.0.1` loopback only) |
| `--no-redact` | Show raw values of sensitive headers in logs |
| `-h, --help` | Show help |

## Security Defaults

- Listens on `127.0.0.1` only by default (warns if bound to `0.0.0.0` or `::`).
- Redacts sensitive headers (`Authorization`, `Cookie`, `*Secret*`, `*Token*`, `*Signature*`, `*Api-Key*`) in logs by default.
- Caps incoming webhook payload size (`1 MB` default, returns `413` if exceeded) with automatic request decompression disabled.
- Sanitizes CRLF and control characters to prevent log injection.
- Adds `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Cache-Control: no-store`, and `Referrer-Policy: no-referrer`.
- Creates log files with `0600` permissions on Linux/macOS.

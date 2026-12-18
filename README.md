# Browser Session Manager

An **MCP server** (and reusable .NET library) for scraping websites with
**human-in-the-loop bot-challenge solving**.

When a site blocks automated requests — Cloudflare's *"Just a moment..."*,
Turnstile, reCAPTCHA, or plain `403/429/503` — the server opens a **visible
Chrome window** for a human to solve the challenge once. The solved session
(cookies + browser User-Agent) is persisted **per host** and replayed on every
future request, so most sites need exactly one human solve, ever.

## How it works

1. A plain HTTP request is made first, reusing any saved session for the host.
2. **Block detection**: HTTP `403`/`429`/`503`, or an HTML response containing
   challenge markers (`Just a moment...`, `cf-turnstile`, `g-recaptcha`).
3. If blocked and a human wait is configured, a **headed Google Chrome** window
   opens on the URL and waits for a human to solve the challenge
   (bounded by `human_wait_seconds`, default 180s).
4. The solved session is saved per host (`<host>.state.json` + `<host>.meta.json`).
5. The request is replayed with the fresh cookies/User-Agent and the content
   is returned (raw HTML or readable text).

Unblocked sites never launch a browser — the fast path is a plain HTTP GET.

## Requirements

- [.NET SDK](https://dotnet.microsoft.com/download) 10 or 11 (project targets `net11.0`)
- **Google Chrome** installed (the server launches the real Chrome channel)
- Any OS that runs .NET; developed and verified on Windows 11

## Build

```bash
dotnet build src/BrowserSessionManager.csproj -c Release
```

Executable: `src/bin/Release/net11.0/BrowserSessionManager.exe`

### macOS / Linux

GitHub Releases ship per-platform zips (`BrowserSessionManager-v<version>-<rid>.zip`
for `win-x64`, `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`) containing a
native apphost binary plus all dependencies. Alternatively, build anywhere and
run the portable dll with the .NET 11 runtime installed:

```bash
dotnet build src/BrowserSessionManager.csproj -c Release
dotnet src/bin/Release/net11.0/BrowserSessionManager.dll
```

For MCP client configs on macOS/Linux, point `command` at the apphost binary
in the zip, or use `"command": "dotnet", "args": [".../BrowserSessionManager.dll"]`.

## Run as an MCP server (stdio)

The server speaks MCP over **stdio** (JSON-RPC 2.0). Server name:
`browser-session`. All logging goes to stderr; stdout carries only the
protocol stream.

### Hermes Agent

```bash
hermes mcp add browser-session \
  --command <repo>/src/bin/Release/net11.0/BrowserSessionManager.exe \
  --env BSM_STATE_DIR=<dir>/browser_sessions
hermes config set mcp_servers.browser-session.timeout 600
```

Then restart the agent. Tools appear as `mcp_browser-session_*`.
**Raise `timeout` above the default 120** — a `scrape_url` call blocks while a
human solves the challenge.

### Any other MCP client (`.mcp.json` / Claude Desktop style)

```json
{
  "mcpServers": {
    "browser-session": {
      "type": "stdio",
      "command": "D:/LLM/Git/BrowserSessionManager/src/bin/Release/net11.0/BrowserSessionManager.exe",
      "env": { "BSM_STATE_DIR": "D:/LLM/Hermes/browser_sessions" }
    }
  }
}
```

On macOS/Linux, if the apphost binary isn't executable for your platform, use
`"command": "dotnet", "args": ["<repo>/src/bin/Release/net11.0/BrowserSessionManager.dll"]`.

## Tools

### `scrape_url`

Fetch a web page with automatic bot-challenge handling.

| Param | Default | Description |
|---|---|---|
| `url` | — | Absolute `http`/`https` URL to fetch |
| `human_wait_seconds` | `180` | Seconds to wait for a human to solve the challenge. `0` = never open a browser (report the block and return). Clamped to 0..1800 |
| `mode` | `html` | `html` (raw) or `text` (readable text, scripts/styles removed) |
| `max_chars` | `100000` | Max characters returned; longer content is truncated. Clamped 1000..2000000 |

Returns a JSON string:

```json
{
  "ok": true,
  "status_code": 200,
  "final_url": "https://example.com/",
  "content_type": "text/html; charset=utf-8",
  "content": "...",
  "truncated": false,
  "blocked": false,
  "human_interaction": "not_required",
  "session_saved": false,
  "error": null
}
```

`human_interaction` values — how to react:

| Value | Meaning |
|---|---|
| `not_required` | Site didn't block; content returned |
| `resolved_from_saved_session` | Another parallel/previous call solved it; reused |
| `window_opened_and_solved` | Human solved the challenge in the Chrome window; fresh content returned |
| `window_opened_but_still_blocked` | Window opened, but the site still blocks after solving |
| `wait_timeout` | Human didn't solve within `human_wait_seconds` |
| `window_closed_by_user` | Chrome window was closed before solving |
| `required_not_attempted` | Blocked, but `human_wait_seconds=0` — no browser opened |
| `launch_failed` | Chrome could not be launched (see `error`) |

### `list_sessions`

Lists hosts with saved sessions: `{ok, sessions: [{host, cookie_count, user_agent, last_modified_utc}]}`.

### `clear_session`

Deletes the saved session for a host so the next scrape starts fresh
(use when a site keeps blocking despite a "solved" session, or to rotate
identity): `{ok, cleared, host}`. Accepts a host or a full URL.

## Session storage

Controlled by the `BSM_STATE_DIR` environment variable. Default: the OS
LocalApplicationData folder → `%LocalAppData%\BrowserSessionManager\sessions`
on Windows. Files per host:

- `<host>.state.json` — Playwright storage state (cookies)
- `<host>.meta.json` — the browser User-Agent recorded during the solve

## Use as a library

The core engine is independent of MCP (`BrowserSessionManager.Core`):

```csharp
using BrowserSessionManager.Core;

using var mgr = new BrowserSessionManager(stateDir: "sessions");
mgr.HumanInteractionRequired += (host, url) => Console.WriteLine($"Solve {host}");

var result = await mgr.FetchAsync("https://example.com", humanWaitSeconds: 120);
if (result.Success) Console.WriteLine(result.Content);
```

`FetchAsync` returns a `FetchResult` (`Success`, `StatusCode`, `FinalUrl`,
`ContentType`, `Content`, `WasBlocked`, `HumanWindowOpened`, `SessionSaved`,
`Error`, ...). A legacy `GetAsync(url)` (unbounded human wait) is kept for
compatibility.

## Project layout

```
BrowserSessionManager.csproj   (src/)  net11.0 exe; Playwright + ModelContextProtocol + Hosting + AngleSharp
src/Program.cs                         stdio MCP host (browser-session v1.1.0)
src/ScrapeTools.cs                     MCP tools: scrape_url, list_sessions, clear_session
src/BrowserSessionManager.cs           core engine: fetch, block detection, browser solve, session persistence
```

## Caveats

- Block detection is heuristic (Cloudflare/Turnstile/reCAPTCHA markers +
  403/429/503). Other anti-bot systems (Akamai, PerimeterX, DataDome) may not
  be detected and will pass through as "success" with challenge HTML.
- A tool call **blocks** while the human solves — configure your MCP client's
  per-call timeout accordingly (Hermes: `timeout: 600`).
- Browser work is serialized per process (one Chrome window at a time), so
  parallel scrapes of blocked hosts share a single solve.
- The saved session is tied to the recorded User-Agent; if the site rotates
  its challenge aggressively, `clear_session` and re-solve.
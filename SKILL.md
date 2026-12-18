---
name: browser-session-mcp
description: Use when scraping bot-protected websites (Cloudflare/Turnstile/reCAPTCHA); MCP server with human-in-the-loop challenge solving and per-host session reuse.
---

# Browser Session Manager — agent skill

Scrape websites that block automation. This repo is an **MCP stdio server**
(name: `browser-session`) plus a .NET library. When a site blocks a request,
a visible Chrome window opens for a human to solve the challenge once; the
solved session (cookies + User-Agent) is persisted per host and replayed on
future requests.

## When to use

- Any web fetch that may hit Cloudflare "Just a moment...", Turnstile,
  reCAPTCHA, or returns 403/429/503.
- Repeated scraping of the same protected host — after the first human solve,
  subsequent calls need no browser at all.

## Setup (once)

```bash
# requirements: .NET SDK 10/11, Google Chrome installed
dotnet build src/BrowserSessionManager.csproj -c Release
# exe: src/bin/Release/net11.0/BrowserSessionManager.exe
```

Register with your MCP client (stdio):

```json
{
  "mcpServers": {
    "browser-session": {
      "type": "stdio",
      "command": "<repo>/src/bin/Release/net11.0/BrowserSessionManager.exe",
      "env": { "BSM_STATE_DIR": "<writable dir>/browser_sessions" }
    }
  }
}
```

Hermes Agent: `hermes mcp add browser-session --command <exe> --env
BSM_STATE_DIR=<dir>` then `hermes config set
mcp_servers.browser-session.timeout 600` and restart the agent.

**Critical:** set your client's per-tool-call timeout to ≥ 600s. A `scrape_url`
call blocks while a human solves the challenge (up to `human_wait_seconds`).

## Tools

### `scrape_url(url, human_wait_seconds=180, mode="html", max_chars=100000)`

Always call this to fetch a page. Returns JSON:
`{ok, status_code, final_url, content_type, content, truncated, blocked,
human_interaction, session_saved, error}`.

Act on `human_interaction`:

- `not_required` / `resolved_from_saved_session` — done, use `content`.
- `window_opened_and_solved` — done; a human solved it, fresh content returned.
- `window_opened_but_still_blocked` — site still blocks after a solve; try
  `clear_session` then retry with a larger `human_wait_seconds`, or give up.
- `wait_timeout` / `window_closed_by_user` — the human step didn't complete;
  retry with a larger `human_wait_seconds` and tell the user a Chrome window
  will open and they must solve the challenge in it.
- `required_not_attempted` — you passed `human_wait_seconds=0`; retry with the
  default (180) so the browser opens.
- `launch_failed` — Chrome missing/broken; check the `error` field.

Tips:
- Use `mode="text"` for readable content (scripts/styles stripped) — cheaper
  for an LLM context than raw HTML.
- `max_chars` caps returned content (default 100k).
- `human_wait_seconds=0` is for *probing*: it reports the block without
  opening a browser.

### `list_sessions()`

`{ok, sessions: [{host, cookie_count, user_agent, last_modified_utc}]}` —
hosts with saved solved sessions.

### `clear_session(host)`

Deletes a host's saved session (accepts host or full URL) so the next scrape
re-solves. Use when a site keeps blocking despite a "solved" session.

## Gotchas

- **You cannot solve the challenge yourself** — a real human must click/solve
  in the Chrome window. Always inform the user before a call that may open it.
- Detection is heuristic (Cloudflare/Turnstile/reCAPTCHA + 403/429/503).
  Akamai/PerimeterX/DataDome may slip through as `ok=true` with challenge HTML
  in `content` — sanity-check content when it matters.
- One Chrome window at a time per server process; parallel blocked fetches
  serialize and share the solve.
- Sessions persist in `BSM_STATE_DIR` (default: OS LocalApplicationData
  folder). They are identity data — treat the directory as sensitive.
- The MCP server writes logs to **stderr**; stdout is protocol-only.

## Library use (no MCP)

```csharp
using BrowserSessionManager.Core;

using var mgr = new BrowserSessionManager(stateDir: "sessions");
var result = await mgr.FetchAsync("https://example.com", humanWaitSeconds: 120);
```

`FetchResult`: `Success`, `StatusCode`, `FinalUrl`, `ContentType`, `Content`,
`WasBlocked`, `HumanWindowOpened`, `SessionSaved`, `Error`, ...
Legacy `GetAsync(url)` keeps the original unbounded-wait behavior.
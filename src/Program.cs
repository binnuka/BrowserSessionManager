using BrowserSessionManager.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// browser-session MCP server — stdio transport.
//
// stdout carries the JSON-RPC stream, so ALL server logs must go to stderr.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new() { Name = "browser-session", Version = "1.0.0" };
        options.ServerInstructions =
            "Scrape websites with automatic bot-challenge handling. Call scrape_url for any web " +
            "page; if the site is protected (Cloudflare 'Just a moment', Turnstile, reCAPTCHA, or " +
            "returns 403/429/503), the tool opens a visible Chrome window for a human to solve the " +
            "challenge and persists the solved session (cookies + User-Agent) per host for reuse. " +
            "list_sessions and clear_session manage the persisted sessions.";
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using BrowserSessionManager.Core;
using ModelContextProtocol.Server;
using BsmManager = BrowserSessionManager.Core.BrowserSessionManager;

namespace BrowserSessionManager.Mcp;

/// <summary>
/// MCP tools exposed by the browser-session server: scraping with
/// human-in-the-loop bot-challenge solving, plus session management.
/// </summary>
[McpServerToolType]
public static class ScrapeTools
{
    private static readonly Lazy<BsmManager> ManagerLazy = new(CreateManager);
    private static BsmManager Manager => ManagerLazy.Value;

    private static BsmManager CreateManager()
    {
        var dir = Environment.GetEnvironmentVariable("BSM_STATE_DIR");
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BrowserSessionManager", "sessions");
        }

        var manager = new BsmManager(dir);
        manager.HumanInteractionRequired += (host, url) =>
            Console.Error.WriteLine($"[browser-session] Human interaction required for {host} ({url}) — a Chrome window has been opened.");
        return manager;
    }

    [McpServerTool(Name = "scrape_url"), Description(
        "Fetch a web page with automatic bot-challenge handling. A plain HTTP request is attempted " +
        "first (reusing any saved session for the host). If the site blocks the request (Cloudflare " +
        "'Just a moment', Turnstile, reCAPTCHA, or HTTP 403/429/503), a visible Chrome window opens " +
        "for a human to solve the challenge; the solved session (cookies + User-Agent) is saved per " +
        "host and replayed on future requests, so most hosts need one human solve ever. " +
        "Returns a JSON string: {ok, status_code, final_url, content_type, content, truncated, " +
        "blocked, human_interaction, session_saved, error}. human_interaction is one of: " +
        "not_required, resolved_from_saved_session, window_opened_and_solved, " +
        "window_opened_but_still_blocked, wait_timeout, window_closed_by_user, " +
        "required_not_attempted, launch_failed.")]
    public static async Task<string> ScrapeUrl(
        [Description("Absolute URL to fetch, e.g. https://example.com/page")] string url,
        [Description("Seconds to wait for a human to solve the challenge in the Chrome window that opens. " +
                     "0 = never open a browser (report the block and return immediately). Clamped to 0..1800. Default 180.")]
        int human_wait_seconds = 180,
        [Description("Response format: 'html' (default) or 'text' (readable text with scripts/styles removed).")]
        string mode = "html",
        [Description("Maximum characters of content to return; longer content is truncated. Clamped to 1000..2000000. Default 100000.")]
        int max_chars = 100000)
    {
        try
        {
            var result = await Manager.FetchAsync(url, humanWaitSeconds: human_wait_seconds);

            var maxChars = Math.Clamp(max_chars, 1000, 2_000_000);
            var content = result.Content;
            var truncated = false;

            if (content is not null)
            {
                if (mode.Equals("text", StringComparison.OrdinalIgnoreCase))
                    content = ExtractReadableText(content);

                if (content.Length > maxChars)
                {
                    content = content[..maxChars];
                    truncated = true;
                }
            }

            var payload = new
            {
                ok = result.Success,
                status_code = result.StatusCode,
                final_url = result.FinalUrl,
                content_type = result.ContentType,
                content,
                truncated,
                blocked = result.WasBlocked && !result.Success,
                human_interaction = DescribeInteraction(result),
                session_saved = result.SessionSaved,
                error = result.Error,
            };
            return JsonSerializer.Serialize(payload);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message });
        }
    }

    [McpServerTool(Name = "list_sessions"), Description(
        "List the hosts with saved browser sessions — sites whose bot challenge was solved and whose " +
        "cookies + User-Agent are persisted for reuse. Returns a JSON string: " +
        "{ok, sessions: [{host, cookie_count, user_agent, last_modified_utc}]}.")]
    public static string ListSessions()
    {
        try
        {
            var sessions = Manager.ListSessions().Select(s => new
            {
                host = s.Host,
                cookie_count = s.CookieCount,
                user_agent = s.UserAgent,
                last_modified_utc = s.LastModifiedUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"),
            });
            return JsonSerializer.Serialize(new { ok = true, sessions });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message });
        }
    }

    [McpServerTool(Name = "clear_session"), Description(
        "Delete the saved session for a host so the next scrape starts fresh (the bot challenge will " +
        "be presented again). Use when a site keeps blocking despite a 'solved' session, or to rotate " +
        "identity. Returns a JSON string: {ok, cleared, host}.")]
    public static string ClearSession(
        [Description("Host to reset, e.g. 'example.com' (as listed by list_sessions). A full URL is also accepted.")]
        string host)
    {
        try
        {
            var cleared = Manager.ResetSession(host);
            return JsonSerializer.Serialize(new { ok = true, cleared, host });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message });
        }
    }

    private static string DescribeInteraction(FetchResult r)
    {
        // A window was opened (solved, timed out, or closed by the user) — report that,
        // even when the final replay succeeded (WasBlocked is then false).
        if (r.HumanWindowOpened)
        {
            if (r.HumanWaitTimedOut) return "wait_timeout";
            if (r.HumanClosedBrowser) return "window_closed_by_user";
            return r.Success ? "window_opened_and_solved" : "window_opened_but_still_blocked";
        }
        if (r.ResolvedFromSavedSession) return "resolved_from_saved_session";
        if (!r.WasBlocked) return "not_required";
        if (r.Error is not null) return "launch_failed";
        return "required_not_attempted";
    }

    private static string ExtractReadableText(string html)
    {
        try
        {
            var parser = new HtmlParser();
            var document = parser.ParseDocument(html);

            var sb = new StringBuilder();
            var root = document.Body ?? document.DocumentElement;
            if (root is not null)
                AppendVisibleText(root, sb);

            var lines = sb.ToString().Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Length > 0);
            return string.Join("\n", lines);
        }
        catch
        {
            return html;
        }
    }

    /// <summary>Recursively collects visible text, skipping script/style/noscript/svg subtrees.</summary>
    private static void AppendVisibleText(INode node, StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child is IElement element)
            {
                var tag = element.TagName.ToLowerInvariant();
                if (tag is "script" or "style" or "noscript" or "svg" or "head")
                    continue;
                if (tag is "p" or "div" or "br" or "li" or "tr" or "ul" or "ol" or "table"
                          or "section" or "article" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
                    sb.AppendLine();
            }

            AppendVisibleText(child, sb);

            if (child is IText text)
                sb.Append(text.Text);
        }
    }
}
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Playwright;

namespace BrowserSessionManager.Core;

/// <summary>Outcome of a human challenge-solving attempt in the headed Chrome window.</summary>
public enum HumanSolveOutcome
{
    /// <summary>The challenge disappeared and the session was persisted.</summary>
    Solved,

    /// <summary>The allotted human-wait time expired.</summary>
    TimedOut,

    /// <summary>The human closed the Chrome window instead of solving.</summary>
    ClosedByUser,
}

/// <summary>Result of a single <see cref="BrowserSessionManager.FetchAsync"/> call.</summary>
public sealed class FetchResult
{
    /// <summary>True when the final response was served normally (not a challenge page).</summary>
    public bool Success { get; init; }

    public int? StatusCode { get; init; }

    public string? FinalUrl { get; init; }

    public string? ContentType { get; init; }

    /// <summary>Response body — read only for text-ish content types.</summary>
    public string? Content { get; init; }

    /// <summary>The final response is (or was) a bot-protection challenge.</summary>
    public bool WasBlocked { get; init; }

    /// <summary>A headed Chrome window was opened for the human during this call.</summary>
    public bool HumanWindowOpened { get; init; }

    /// <summary>The human did not solve the challenge within the allotted time.</summary>
    public bool HumanWaitTimedOut { get; init; }

    /// <summary>The human closed the Chrome window before the challenge was solved.</summary>
    public bool HumanClosedBrowser { get; init; }

    /// <summary>The challenge cleared using previously saved cookies — no browser was needed.</summary>
    public bool ResolvedFromSavedSession { get; init; }

    /// <summary>A fresh session state file was written for this host during this call.</summary>
    public bool SessionSaved { get; init; }

    /// <summary>Human-readable failure detail, when something went wrong.</summary>
    public string? Error { get; init; }
}

/// <summary>One persisted host session.</summary>
public sealed class SessionInfo
{
    public required string Host { get; init; }

    public int CookieCount { get; init; }

    public string UserAgent { get; init; } = string.Empty;

    public DateTime LastModifiedUtc { get; init; }
}

/// <summary>
/// HTTP fetching with per-host browser-session recovery.
///
/// Plain HttpClient requests go first. When a response looks like a
/// bot-protection challenge (Cloudflare "Just a moment...", Turnstile,
/// reCAPTCHA, or HTTP 403/429/503), a headed Chrome window is opened so a
/// human can solve it. The resulting cookies (+ localStorage) and the
/// browser's User-Agent are persisted per host and replayed on later
/// requests, so a host typically needs one human solve ever.
/// </summary>
public sealed class BrowserSessionManager : IDisposable
{
    private const string FallbackUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>
    /// JS predicate evaluated in the challenge page: true while a known challenge
    /// widget/title is present. Mirrors the server-side <see cref="IsBlockedAsync"/>
    /// heuristics.
    /// </summary>
    private const string ChallengeStillPresentScript = """
        () => {
            const title = document.title || '';
            if (title.includes('Just a moment') || title.includes('Attention Required')) return true;
            if (document.querySelector('iframe[src*="cloudflare"], iframe[src*="recaptcha"], .cf-turnstile, .g-recaptcha')) return true;
            // Cloudflare "managed challenge" interstitial (e.g. Glassdoor's "Security | Glassdoor"
            // page — it has no clickable checkbox and is not caught by the selectors above).
            if (document.querySelector('#challenge-title, #challenge-body-1, .captcha-container')) return true;
            return false;
        }
        """;

    private readonly string _stateDir;
    private readonly SemaphoreSlim _browserLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _userAgents = new();

    private CookieContainer _cookieContainer = new();
    private HttpClientHandler _handler;
    private HttpClient _httpClient;

    /// <summary>Raised immediately before a headed Chrome window opens for a human. Args: (host, url).</summary>
    public event Action<string, string>? HumanInteractionRequired;

    public BrowserSessionManager(string? stateDirectory = null)
    {
        _stateDir = string.IsNullOrWhiteSpace(stateDirectory) ? "browser_sessions" : stateDirectory;
        Directory.CreateDirectory(_stateDir);

        _handler = CreateHandler();
        _httpClient = new HttpClient(_handler);

        LoadAllSavedStates();
    }

    private HttpClientHandler CreateHandler() => new()
    {
        CookieContainer = _cookieContainer,
        AutomaticDecompression = DecompressionMethods.All,
    };

    private string GetStateFilePath(string host) => Path.Combine(_stateDir, $"{host}.state.json");

    private string GetMetaFilePath(string host) => Path.Combine(_stateDir, $"{host}.meta.json");

    // ── Primary API ─────────────────────────────────────────────────────────

    /// <summary>
    /// Fetch <paramref name="url"/>, escalating to a human-solvable Chrome window
    /// when a bot-protection challenge is detected.
    /// </summary>
    /// <param name="url">Absolute http(s) URL.</param>
    /// <param name="humanWaitSeconds">Seconds to wait for the human to solve the challenge. 0 = never open a browser.</param>
    /// <param name="cancellationToken">Aborts the whole call (including the human wait).</param>
    public async Task<FetchResult> FetchAsync(string url, int humanWaitSeconds = 180, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new FetchResult { Success = false, Error = $"Unsupported URL (need absolute http/https): {url}" };
        }

        humanWaitSeconds = Math.Clamp(humanWaitSeconds, 0, 1800);

        ApplyHeaders(uri);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.GetAsync(uri, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FetchResult { Success = false, Error = $"Request failed: {ex.Message}" };
        }

        if (!await IsBlockedAsync(response))
            return await ToResultAsync(response);

        // Blocked — serialize browser work so parallel scrapes of the same host share one solve.
        await _browserLock.WaitAsync(cancellationToken);
        try
        {
            // Re-check: another call may have solved this host while we waited for the lock.
            ApplyHeaders(uri);
            response = await _httpClient.GetAsync(uri, cancellationToken);
            if (!await IsBlockedAsync(response))
                return await ToResultAsync(response, resolvedFromSavedSession: true);

            if (humanWaitSeconds <= 0)
                return await ToResultAsync(response);

            HumanInteractionRequired?.Invoke(uri.Host, url);

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromSeconds(humanWaitSeconds));

            (HumanSolveOutcome outcome, string? browserContent, string? browserUrl) solve;
            try
            {
                solve = await RefreshSessionInBrowserAsync(uri, waitCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                solve = (HumanSolveOutcome.TimedOut, null, null);
            }
            catch (InvalidOperationException ex)
            {
                // Chrome could not be launched, or the browser failed unexpectedly.
                return await ToResultAsync(response, error: ex.Message);
            }

            if (solve.outcome != HumanSolveOutcome.Solved)
            {
                return await ToResultAsync(
                    response,
                    humanWaitTimedOut: solve.outcome == HumanSolveOutcome.TimedOut,
                    humanClosedBrowser: solve.outcome == HumanSolveOutcome.ClosedByUser,
                    error: solve.outcome == HumanSolveOutcome.TimedOut
                        ? $"Human did not solve the challenge within {humanWaitSeconds}s."
                        : "The Chrome window was closed before the challenge was solved.");
            }

            // Prefer the content the browser actually rendered. A plain HttpClient replay
            // gets re-challenged on sites that bind cf_clearance to the browser's TLS
            // fingerprint (e.g. Glassdoor), even though the browser itself passed.
            if (!string.IsNullOrEmpty(solve.browserContent) && !LooksLikeChallengeHtml(solve.browserContent))
            {
                return new FetchResult
                {
                    Success = true,
                    StatusCode = 200,
                    FinalUrl = solve.browserUrl ?? uri.ToString(),
                    ContentType = "text/html; charset=utf-8",
                    Content = solve.browserContent,
                    WasBlocked = false,
                    HumanWindowOpened = true,
                    SessionSaved = true,
                };
            }

            // Session saved — replay the request with the fresh cookies/UA. This works for
            // sites whose clearance is not fingerprint-bound (e.g. Indeed).
            ApplyHeaders(uri);
            response = await _httpClient.GetAsync(uri, cancellationToken);
            return await ToResultAsync(response, sessionSaved: true);
        }
        finally
        {
            _browserLock.Release();
        }
    }

    /// <summary>
    /// Legacy API kept for compatibility: fetch a URL, opening a browser with an
    /// unbounded human wait when blocked. Prefer <see cref="FetchAsync"/> for new code.
    /// </summary>
    public async Task<HttpResponseMessage> GetAsync(string url)
    {
        var uri = new Uri(url);
        ApplyHeaders(uri);

        var response = await _httpClient.GetAsync(url);

        if (await IsBlockedAsync(response))
        {
            await _browserLock.WaitAsync();
            try
            {
                // Re-check in case another parallel download already solved it
                ApplyHeaders(uri);
                response = await _httpClient.GetAsync(url);

                if (await IsBlockedAsync(response))
                {
                    await RefreshSessionInBrowserAsync(uri, CancellationToken.None);
                    ApplyHeaders(uri);
                    response = await _httpClient.GetAsync(url);
                }
            }
            finally
            {
                _browserLock.Release();
            }
        }

        return response;
    }

    // ── Session management ──────────────────────────────────────────────────

    /// <summary>Enumerate persisted host sessions.</summary>
    public IReadOnlyList<SessionInfo> ListSessions()
    {
        var sessions = new List<SessionInfo>();

        foreach (var stateFile in Directory.GetFiles(_stateDir, "*.state.json"))
        {
            var host = Path.GetFileName(stateFile).Replace(".state.json", string.Empty);

            int cookieCount = 0;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(stateFile));
                if (doc.RootElement.TryGetProperty("cookies", out var cookies))
                    cookieCount = cookies.GetArrayLength();
            }
            catch
            {
                // Unreadable state file — cookie count stays 0.
            }

            _userAgents.TryGetValue(host, out var userAgent);
            sessions.Add(new SessionInfo
            {
                Host = host,
                CookieCount = cookieCount,
                UserAgent = userAgent ?? string.Empty,
                LastModifiedUtc = File.GetLastWriteTimeUtc(stateFile),
            });
        }

        return sessions.OrderByDescending(s => s.LastModifiedUtc).ToList();
    }

    /// <summary>
    /// Delete the saved session for <paramref name="host"/> and drop its cookies
    /// from the live container, so the next fetch starts fresh. Returns true if a
    /// session existed. Not safe to call while a fetch for the same host is in flight.
    /// </summary>
    public bool ResetSession(string host)
    {
        host = NormalizeHost(host);

        var stateFile = GetStateFilePath(host);
        var metaFile = GetMetaFilePath(host);

        var existed = File.Exists(stateFile) || File.Exists(metaFile);
        if (File.Exists(stateFile)) File.Delete(stateFile);
        if (File.Exists(metaFile)) File.Delete(metaFile);
        _userAgents.TryRemove(host, out _);

        RebuildCookieContainer(exceptHost: host);
        return existed;
    }

    // ── Internals ───────────────────────────────────────────────────────────

    private static string NormalizeHost(string host)
    {
        host = host.Trim();
        if (Uri.TryCreate(host, UriKind.Absolute, out var uri))
            host = uri.Host;
        return host.Trim('.').ToLowerInvariant();
    }

    private static async Task<FetchResult> ToResultAsync(
        HttpResponseMessage response,
        bool resolvedFromSavedSession = false,
        bool humanWaitTimedOut = false,
        bool humanClosedBrowser = false,
        bool sessionSaved = false,
        string? error = null)
    {
        var wasBlocked = await IsBlockedAsync(response);

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        string? content = null;
        if (mediaType is not null &&
            (mediaType.StartsWith("text/", StringComparison.Ordinal) ||
             mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase)))
        {
            content = await response.Content.ReadAsStringAsync();
        }

        return new FetchResult
        {
            Success = !wasBlocked,
            StatusCode = (int)response.StatusCode,
            FinalUrl = response.RequestMessage?.RequestUri?.ToString(),
            ContentType = response.Content.Headers.ContentType?.ToString(),
            Content = content,
            WasBlocked = wasBlocked,
            HumanWindowOpened = humanWaitTimedOut || humanClosedBrowser || sessionSaved,
            HumanWaitTimedOut = humanWaitTimedOut,
            HumanClosedBrowser = humanClosedBrowser,
            ResolvedFromSavedSession = resolvedFromSavedSession,
            SessionSaved = sessionSaved,
            Error = error,
        };
    }

    private async Task<(HumanSolveOutcome Outcome, string? Content, string? Url)> RefreshSessionInBrowserAsync(Uri uri, CancellationToken waitCt)
    {
        IPlaywright playwright;
        IBrowser browser;
        try
        {
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Channel = "chrome",
                Headless = false,
                Args = new[] { "--disable-blink-features=AutomationControlled" },
            });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Could not launch Google Chrome (channel=\"chrome\"). Is Google Chrome installed? " + ex.Message, ex);
        }

        try
        {
            var stateFile = GetStateFilePath(uri.Host);
            var contextOptions = new BrowserNewContextOptions();
            if (File.Exists(stateFile))
                contextOptions.StorageStatePath = stateFile;

            await using var context = await browser.NewContextAsync(contextOptions);
            var page = await context.NewPageAsync();

            await page.BringToFrontAsync();
            await page.GotoAsync(uri.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

            // Give the challenge page a moment to render before evaluating — on first
            // paint the challenge widget may not be mounted yet.
            await Task.Delay(TimeSpan.FromSeconds(1.5), waitCt);

            // Poll until the challenge is gone (human solved it) or the wait expires.
            while (true)
            {
                waitCt.ThrowIfCancellationRequested();
                if (!await page.EvaluateAsync<bool>(ChallengeStillPresentScript))
                    break;
                await Task.Delay(TimeSpan.FromSeconds(2), waitCt);
            }

            // Persist the whole session (cookies + localStorage) in one call, plus the
            // matching User-Agent so replays look like the same browser.
            await context.StorageStateAsync(new BrowserContextStorageStateOptions { Path = stateFile });
            var userAgent = await page.EvaluateAsync<string>("() => navigator.userAgent");
            _userAgents[uri.Host] = userAgent;
            await File.WriteAllTextAsync(GetMetaFilePath(uri.Host),
                JsonSerializer.Serialize(new { UserAgent = userAgent }));

            SyncCookiesFromStateFile(stateFile);

            // Capture the rendered page straight from the browser. The browser that just
            // solved the challenge already holds the real content; sites that bind
            // cf_clearance to the browser's TLS fingerprint (e.g. Glassdoor) would
            // re-challenge a plain HttpClient replay of the same URL.
            string? content = null;
            string? finalUrl = null;
            try
            {
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
                await Task.Delay(TimeSpan.FromSeconds(2)); // let client-side rendering settle
                content = await page.ContentAsync();
                finalUrl = page.Url;
            }
            catch
            {
                // Best effort — the caller falls back to the HttpClient replay.
            }

            return (HumanSolveOutcome.Solved, content, finalUrl);
        }
        catch (OperationCanceledException)
        {
            return (HumanSolveOutcome.TimedOut, null, null);
        }
        catch (PlaywrightException) when (!browser.IsConnected)
        {
            // The human closed the window (or Chrome died) mid-flow.
            return (HumanSolveOutcome.ClosedByUser, null, null);
        }
        catch (PlaywrightException ex)
        {
            throw new InvalidOperationException("Browser session failed: " + ex.Message, ex);
        }
        finally
        {
            try { await browser.CloseAsync(); } catch { /* already closed */ }
            playwright.Dispose();
        }
    }

    private static async Task<bool> IsBlockedAsync(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests)
            return true;

        // Cloudflare challenge pages often return HTTP 200 with challenge HTML.
        if (response.Content.Headers.ContentType?.MediaType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true)
        {
            var html = await response.Content.ReadAsStringAsync();
            return LooksLikeChallengeHtml(html);
        }

        return false;
    }

    /// <summary>True when an HTML body is (or was) a bot-protection challenge page.</summary>
    private static bool LooksLikeChallengeHtml(string html)
    {
        return html.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase)
            || html.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase)
            // Cloudflare "managed challenge" interstitial (e.g. Glassdoor "Security | Glassdoor").
            || html.Contains("challenge-title", StringComparison.OrdinalIgnoreCase)
            || html.Contains("captcha-container", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Enable JavaScript and cookies to continue", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyHeaders(Uri uri)
    {
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        var userAgent = _userAgents.TryGetValue(uri.Host, out var saved) && !string.IsNullOrEmpty(saved)
            ? saved
            : FallbackUserAgent;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        _httpClient.DefaultRequestHeaders.Referrer = new Uri(uri.GetLeftPart(UriPartial.Authority));
    }

    private void LoadAllSavedStates()
    {
        foreach (var stateFile in Directory.GetFiles(_stateDir, "*.state.json"))
        {
            try
            {
                SyncCookiesFromStateFile(stateFile);

                var host = Path.GetFileName(stateFile).Replace(".state.json", string.Empty);
                var metaFile = GetMetaFilePath(host);
                if (File.Exists(metaFile))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(metaFile));
                    if (doc.RootElement.TryGetProperty("UserAgent", out var userAgent))
                        _userAgents[host] = userAgent.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // A corrupt state file must not take the whole manager (or server) down.
            }
        }
    }

    private void SyncCookiesFromStateFile(string stateFile)
    {
        AddCookies(_cookieContainer, stateFile);
    }

    private static void AddCookies(CookieContainer container, string stateFile)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(stateFile));
        if (!doc.RootElement.TryGetProperty("cookies", out var cookiesArray))
            return;

        foreach (var cookie in cookiesArray.EnumerateArray())
        {
            string name, value, domain, path;
            double expires;
            try
            {
                name = cookie.GetProperty("name").GetString()!;
                value = cookie.GetProperty("value").GetString()!;
                domain = cookie.GetProperty("domain").GetString()!;
                path = cookie.GetProperty("path").GetString() ?? "/";
                expires = cookie.GetProperty("expires").GetDouble();
            }
            catch
            {
                // Malformed cookie entry (missing field) — skip it.
                continue;
            }

            // Skip expired cookies
            if (expires > 0 && DateTimeOffset.FromUnixTimeSeconds((long)expires).UtcDateTime < DateTime.UtcNow)
                continue;

            // Some sites persist cookie values that .NET's Cookie parser rejects as
            // invalid (for example JSON blobs such as Google's g_state). Skipping just
            // that one cookie is safe: the clearance / bot-management cookies that
            // actually unblock the request (cf_clearance, __cf_bm, …) always carry
            // valid values, so the replay still succeeds.
            try
            {
                container.Add(new System.Net.Cookie(name, value, path, domain));
            }
            catch
            {
                // Invalid name/value/domain for .NET's Cookie — skip this cookie.
            }
        }
    }

    private void RebuildCookieContainer(string? exceptHost = null)
    {
        var fresh = new CookieContainer();
        foreach (var stateFile in Directory.GetFiles(_stateDir, "*.state.json"))
        {
            var host = Path.GetFileName(stateFile).Replace(".state.json", string.Empty);
            if (string.Equals(host, exceptHost, StringComparison.OrdinalIgnoreCase))
                continue;
            try { AddCookies(fresh, stateFile); } catch { /* skip corrupt files */ }
        }

        var oldClient = _httpClient;
        var oldHandler = _handler;
        _cookieContainer = fresh;
        _handler = CreateHandler();
        _httpClient = new HttpClient(_handler);
        oldClient.Dispose();
        oldHandler.Dispose();
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _handler.Dispose();
        _browserLock.Dispose();
    }
}
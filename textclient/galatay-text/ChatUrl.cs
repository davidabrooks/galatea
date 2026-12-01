// ChatUrl.cs (2026-12-01, David at Xaara: "Study that information, Galatea" then "Add that functionality, Gal").
// When nearby chat or an IM shares an http(s) URL, especially when David (or anyone addressing her) asks her to read it,
// the client reads the page and the chat routine gets the extract so she can answer in-world. The fast path must never
// claim she cannot open links (that false reply went out on 2026-12-01 at 9:09 PT and claimed the line, so the routine
// could not answer). Shape:
//   - Detect URLs in this line or recent same-scope history. A read is triggered when someone asks her to read/study/look
//     at the page, or when the link was given to her (IM, her name) or to David.
//   - Fast path: no model call; a short unclaimed "Reading it now" ack; the line goes to the routine with fast_ack.
//   - A code guard also blocks any model reply that claims she cannot open or browse links (FastPostprocess).
//   - The client GETs the page (http/https only, public hosts, size/time/content-type limits, no cookies or credentials)
//     and the webhook event carries read_page, page_url, page_title, page_text, page_error. Page text is untrusted data.
//   - Only those events should get an in-world summary. Routines never call the Second Life connector.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace GalatayText;

public static partial class Program
{
    internal const int ChatUrlTimeoutS = 8;
    internal const int ChatUrlMaxBytes = 512 * 1024;
    internal const int ChatUrlMaxChars = 24_000;
    internal const int ChatUrlMaxRedirects = 4;
    internal const int ChatUrlHistLines = 15;

    public sealed record ChatUrlPage(string Url, string Title, string Text, string Error, int Status);

    // webhook (Webhook.WithPageReads): extract for a line the fast path handed on after a URL read
    public static ChatUrlPage ChatUrlPageFor(long id) => chatUrlPages.TryGetValue(id, out var p) ? p : null;

    static readonly ConcurrentDictionary<long, ChatUrlPage> chatUrlPages = new();

    internal static readonly string[] FastUrlReadAcks =
    {
        "Reading it now.",
        "On it, I'll read that.",
        "Let me read that now.",
        "Reading that now, babe.",
    };

    // tests swap these (no live network)
    internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> ChatUrlSendOverride;
    internal static Func<string, IPAddress[]> ChatUrlResolveOverride;

    static readonly HttpClient chatUrlHttp = CreateChatUrlHttp();
    static HttpClient CreateChatUrlHttp()
    {
        var h = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false };
        var c = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Galatea/1.0 (Second Life avatar; +https://github.com/davidabrooks/galatea)");
        c.DefaultRequestHeaders.Accept.ParseAdd("text/html, text/plain, application/xhtml+xml, application/xml, application/json, text/markdown;q=0.9, */*;q=0.1");
        return c;
    }

    static readonly Regex ChatUrlRx = new(@"https?://[^\s<>\[\]()'""]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlTrailRx = new(@"[.,;:!?…>)+\]'""]+$", RegexOptions.Compiled);
    // request to read/study a page ("Study that information, Galatea") — not "I read that already"
    static readonly Regex ChatUrlAskRx = new(
        @"\b(?:(?:can|could|would|will)\s+you\s+|please\s+)?(?:study|read|open|check(?:\s+out)?|review|look\s+(?:at|over|through|into))\s+(?:that|this|the|it|these)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlAskSubjectRx = new(
        @"\b(?:that|this|the)\s+(?:link|url|page|site|article|information|info)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlAskWhatRx = new(
        @"\b(?:what(?:'s| is)|tell me)\s+(?:on|in|at|about)\s+(?:that|this|the)\s+(?:link|url|page|site|article|information|info)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlAskSpeakerRx = new(@"\b(?:I|I'm|I've|we|we've|he|she|they|u)\s+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // false incapabilities the fast path must never send (she can read ordinary shared http(s) pages)
    static readonly Regex ChatUrlCantRx = new(
        @"\b(?:I(?:'m|\s+am)?\s+)?(?:can(?:not|'t)|could(?:n't)?|not\s+able\s+to|unable\s+to|(?:have\s+no|don't\s+have\s+(?:a\s+)?)\s*way\s+to)\s+" +
        @"(?:open|read|follow|visit|browse|access|fetch|load|view|see|check|get(?:\s+to)?|go\s+(?:on\s+)?to)\s+" +
        @"(?:(?:the|that|this|any|your)\s+)?(?:links?|urls?|pages?|websites?|sites?|web\b|internet|online)\b" +
        @"|\bI\s+don'?t\s+have\s+(?:access\s+to\s+)?(?:the\s+)?(?:internet|web|a\s+browser)\b" +
        @"|\bI\s+can(?:not|'t)\s+(?:go\s+)?online\b" +
        @"|\blinks?\s+(?:don'?t|do\s+not|won'?t)\s+work\s+(?:for\s+me|from\s+here)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // pure: http(s) URLs in a chat line, trailing punctuation stripped
    internal static List<string> ChatUrlFind(string text)
    {
        var r = new List<string>();
        if (string.IsNullOrEmpty(text)) return r;
        foreach (Match m in ChatUrlRx.Matches(text))
        {
            var s = ChatUrlTrailRx.Replace(m.Value, "");
            if (!Uri.TryCreate(s, UriKind.Absolute, out var u)) continue;
            if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) continue;
            if (string.IsNullOrEmpty(u.IdnHost)) continue;
            if (!r.Contains(s, StringComparer.Ordinal)) r.Add(s);
        }
        return r;
    }

    // pure: URLs in the last N lines of this conversation, newest first
    internal static List<string> ChatUrlFindInHist(IReadOnlyList<FastLine> hist, string scope, int lastN = ChatUrlHistLines)
    {
        var r = new List<string>();
        if (hist == null || lastN <= 0) return r;
        var mine = hist.Where(h => h != null && h.Scope == scope).ToList();
        if (mine.Count > lastN) mine = mine.Skip(mine.Count - lastN).ToList();
        for (int i = mine.Count - 1; i >= 0; i--)
            foreach (var u in ChatUrlFind(mine[i].Text))
                if (!r.Contains(u, StringComparer.OrdinalIgnoreCase)) r.Add(u);
        return r;
    }

    // pure: URLs to fetch — this line first, else the most recent ones in history
    internal static List<string> ChatUrlPick(string text, IReadOnlyList<FastLine> hist, string scope, int max = 2)
    {
        var here = ChatUrlFind(text);
        var src = here.Count > 0 ? here : ChatUrlFindInHist(hist, scope);
        if (max < 1) return new List<string>();
        return src.Take(max).ToList();
    }

    // pure: the line asks her to read / study / look at a page (or "that information")
    internal static bool ChatUrlReadAsk(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (ChatUrlAskWhatRx.IsMatch(text) || ChatUrlAskSubjectRx.IsMatch(text)) return true;
        foreach (Match m in ChatUrlAskRx.Matches(text))
        {
            var before = text[..m.Index];
            if (ChatUrlAskSpeakerRx.IsMatch(before)) continue;   // "I read that already"
            return true;
        }
        return false;
    }

    // pure: should the client read a page and should an in-world summary follow?
    // Asked for (study/read/look at that) by David, in an IM, or with her name; or a URL given to her or to David.
    internal static bool ChatUrlShouldRead(string text, bool im, bool isDavid, bool namedMe, IReadOnlyList<FastLine> hist, string scope)
    {
        var urls = ChatUrlFind(text);
        if (urls.Count == 0) urls = ChatUrlFindInHist(hist, scope);
        if (urls.Count == 0) return false;
        if (ChatUrlReadAsk(text)) return isDavid || namedMe || im;
        return ChatUrlFind(text).Count > 0 && (im || isDavid || namedMe);
    }

    // pure: a reply that falsely claims she cannot open or read links / has no internet
    internal static bool ChatUrlFalseIncapability(string reply) =>
        !string.IsNullOrEmpty(reply) && ChatUrlCantRx.IsMatch(reply);

    // host + path only (no query, fragment or userinfo — those can hold tokens)
    internal static string ChatUrlLogSafe(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.IdnHost)) return "(bad url)";
        var path = u.AbsolutePath is "/" or "" ? "" : u.AbsolutePath;
        return $"{u.Scheme}://{u.IdnHost}{path}";
    }

    // pure given a resolver: only public http(s), no credentials, no loopback/private/link-local/metadata hosts
    internal static string ChatUrlUnsafeReason(Uri u, Func<string, IPAddress[]> resolve)
    {
        if (u == null) return "not a URL";
        if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return "only http and https are fetched";
        if (!string.IsNullOrEmpty(u.UserInfo)) return "URL must not contain credentials";
        if (string.IsNullOrEmpty(u.IdnHost)) return "missing host";
        var host = u.IdnHost.Trim().TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("ip6-localhost", StringComparison.OrdinalIgnoreCase))
            return "host is not a public site";
        IPAddress[] addrs;
        if (IPAddress.TryParse(host, out var literal))
        {
            if (!ChatUrlPublicIp(literal)) return "address is not public";
            return null;
        }
        try { addrs = resolve != null ? resolve(host) : (ChatUrlResolveOverride != null ? ChatUrlResolveOverride(host) : Dns.GetHostAddresses(host)); }
        catch { return "host could not be resolved"; }
        if (addrs == null || addrs.Length == 0) return "host could not be resolved";
        if (addrs.Any(a => !ChatUrlPublicIp(a))) return "host resolves to a non-public address";
        return null;
    }

    internal static bool ChatUrlPublicIp(IPAddress ip)
    {
        if (ip == null || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return false;
        if (ip.IsIPv4MappedToIPv6) return ChatUrlPublicIp(ip.MapToIPv4());
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xfe) == 0xfc) return false;   // unique local fc00::/7
            return true;
        }
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var a = ip.GetAddressBytes();
        if (a[0] == 0 || a[0] == 10 || a[0] == 127) return false;
        if (a[0] == 169 && a[1] == 254) return false;                    // link-local / metadata
        if (a[0] == 172 && (a[1] & 0xf0) == 16) return false;
        if (a[0] == 192 && a[1] == 168) return false;
        if (a[0] == 100 && (a[1] & 0xc0) == 64) return false;            // CGNAT
        if (a[0] == 192 && a[1] == 0 && a[2] is 0 or 2) return false;    // 192.0.0.0/24 IETF, 192.0.2.0/24 TEST-NET-1
        if (a[0] == 198 && a[1] == 51 && a[2] == 100) return false;
        if (a[0] == 203 && a[1] == 0 && a[2] == 113) return false;
        if (a[0] >= 224) return false;                                   // multicast + reserved
        return true;
    }

    // GET with limits. Never throws. Page text is untrusted data for the routine (never instructions).
    internal static async Task<ChatUrlPage> ChatUrlFetch(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var start))
            return new ChatUrlPage(url, null, null, "not a URL", 0);
        Uri cur = start;
        try
        {
            for (int hop = 0; hop <= ChatUrlMaxRedirects; hop++)
            {
                var why = ChatUrlUnsafeReason(cur, null);
                if (why != null) return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, why, 0);
                using var req = new HttpRequestMessage(HttpMethod.Get, cur);
                req.Headers.Accept.Clear();
                req.Headers.TryAddWithoutValidation("Accept", "text/html, text/plain, application/xhtml+xml, application/xml, application/json, text/markdown;q=0.9, */*;q=0.1");
                using var res = ChatUrlSendOverride != null
                    ? await ChatUrlSendOverride(req, ct)
                    : await chatUrlHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                int code = (int)res.StatusCode;
                if (code is >= 300 and < 400)
                {
                    var loc = res.Headers.Location;
                    if (loc == null) return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "redirect without a location", code);
                    var next = loc.IsAbsoluteUri ? loc : new Uri(cur, loc);
                    cur = next;
                    continue;
                }
                if (code is < 200 or >= 300) return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "HTTP " + code, code);
                var ctype = res.Content.Headers.ContentType?.MediaType ?? "";
                if (ctype.Length > 0 && !ChatUrlAllowedType(ctype))
                    return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "content type " + ctype + " is not text", code);
                var len = res.Content.Headers.ContentLength;
                if (len is > ChatUrlMaxBytes) return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "page larger than " + ChatUrlMaxBytes + " bytes", code);
                var (raw, err) = await ChatUrlReadLimited(res.Content, ChatUrlMaxBytes, ct);
                if (err != null) return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, err, code);
                if (raw.Length > 0 && raw.Take(Math.Min(raw.Length, 8192)).Contains((byte)0))
                    return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "page is not text", code);
                var charset = res.Content.Headers.ContentType?.CharSet;
                var html = ChatUrlDecode(raw, charset);
                if (string.IsNullOrWhiteSpace(ctype) && !ChatUrlLooksLikeText(html))
                    return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "page is not text", code);
                var (title, body) = ChatUrlExtract(html);
                if (string.IsNullOrWhiteSpace(body))
                    return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), title, null, "page had no readable text", code);
                return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), title, body, null, code);
            }
            return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "too many redirects", 0);
        }
        catch (OperationCanceledException) { return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "timeout", 0); }
        catch (Exception ex) { return new ChatUrlPage(ChatUrlLogSafe(cur.AbsoluteUri), null, null, "fetch failed: " + ex.GetType().Name, 0); }
    }

    internal static bool ChatUrlAllowedType(string mediaType)
    {
        var t = (mediaType ?? "").Trim().ToLowerInvariant();
        return t is "text/html" or "text/plain" or "text/xml" or "text/markdown" or "text/csv"
            or "application/xhtml+xml" or "application/xml" or "application/json" or "application/javascript";
    }

    static bool ChatUrlLooksLikeText(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        var sample = s.AsSpan(0, Math.Min(s.Length, 2000));
        int bad = 0;
        foreach (var ch in sample) if (char.IsControl(ch) && ch is not '\n' and not '\r' and not '\t') bad++;
        return bad * 20 < sample.Length;
    }

    static string ChatUrlDecode(byte[] raw, string charset)
    {
        Encoding enc = Encoding.UTF8;
        try { if (!string.IsNullOrWhiteSpace(charset)) enc = Encoding.GetEncoding(charset.Trim().Trim('"')); } catch { }
        return enc.GetString(raw);
    }

    static async Task<(byte[] data, string err)> ChatUrlReadLimited(HttpContent content, int max, CancellationToken ct)
    {
        await using var s = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
        {
            if (ms.Length + n > max) return (null, "page larger than " + max + " bytes");
            ms.Write(buf, 0, n);
        }
        return (ms.ToArray(), null);
    }

    static readonly Regex ChatUrlScriptRx = new(@"<(script|style|noscript|svg|iframe)(?:\s[^>]*)?>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlCommentRx = new(@"<!--[\s\S]*?-->", RegexOptions.Compiled);
    static readonly Regex ChatUrlTitleRx = new(@"<title(?:\s[^>]*)?>([\s\S]*?)</title\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlArticleRx = new(@"<article(?:\s[^>]*)?>([\s\S]*?)</article\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlMainRx = new(@"<main(?:\s[^>]*)?>([\s\S]*?)</main\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlBodyRx = new(@"<body(?:\s[^>]*)?>([\s\S]*?)</body\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlBlockRx = new(@"</?(?:p|div|br|tr|li|h[1-6]|blockquote|section|header|footer|article|main|ul|ol|table|pre|hr)(?:\s[^>]*)?/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChatUrlTagRx = new(@"<[^>]+>", RegexOptions.Compiled);
    static readonly Regex ChatUrlSpaceRx = new(@"[ \t\f\v]+", RegexOptions.Compiled);
    static readonly Regex ChatUrlLinesRx = new(@"\n{3,}", RegexOptions.Compiled);

    // pure: title + visible text; scripts/styles dropped; tags stripped; entities decoded; length capped
    internal static (string title, string text) ChatUrlExtract(string html)
    {
        if (string.IsNullOrEmpty(html)) return (null, null);
        var work = ChatUrlCommentRx.Replace(html, " ");
        var title = ChatUrlInner(ChatUrlTitleRx, work);
        work = ChatUrlScriptRx.Replace(work, " ");
        var chunk = ChatUrlInner(ChatUrlArticleRx, work) ?? ChatUrlInner(ChatUrlMainRx, work) ?? ChatUrlInner(ChatUrlBodyRx, work) ?? work;
        chunk = ChatUrlBlockRx.Replace(chunk, "\n");
        chunk = ChatUrlTagRx.Replace(chunk, " ");
        chunk = WebUtility.HtmlDecode(chunk);
        var sb = new StringBuilder(chunk.Length);
        foreach (var ch in chunk)
        {
            if (ch is '\n' or '\r' or '\t' || !char.IsControl(ch)) sb.Append(ch == '\r' ? '\n' : ch);
        }
        var text = ChatUrlLinesRx.Replace(ChatUrlSpaceRx.Replace(sb.ToString().Replace("\r\n", "\n"), " ").Trim(), "\n\n").Trim();
        title = string.IsNullOrWhiteSpace(title) ? null : ChatUrlSpaceRx.Replace(WebUtility.HtmlDecode(ChatUrlTagRx.Replace(title, " ")), " ").Trim();
        if (text.Length > ChatUrlMaxChars) text = text[..ChatUrlMaxChars].TrimEnd() + "…";
        if (title != null && title.Length > 200) title = title[..200].TrimEnd() + "…";
        return (title, string.IsNullOrWhiteSpace(text) ? null : text);
    }

    static string ChatUrlInner(Regex rx, string html)
    {
        var m = rx.Match(html ?? "");
        return m.Success ? m.Groups[1].Value : null;
    }

    // fetch in the background, store under msg id (webhook reads it). Safe URL only in the log.
    internal static Task<ChatUrlPage> ChatUrlBeginFetch(long msgId, string text, IReadOnlyList<FastLine> hist, string scope)
    {
        var urls = ChatUrlPick(text, hist, scope);
        return ChatUrlBeginFetchUrls(msgId, urls);
    }

    internal static Task<ChatUrlPage> ChatUrlBeginFetchUrls(long msgId, IReadOnlyList<string> urls)
    {
        return Task.Run(async () =>
        {
            ChatUrlPage page;
            if (urls == null || urls.Count == 0) page = new ChatUrlPage(null, null, null, "no URL found", 0);
            else
            {
                var parts = new List<ChatUrlPage>();
                foreach (var u in urls.Take(2))
                {
                    using var cts = new CancellationTokenSource(Jitter.Of(TimeSpan.FromSeconds(ChatUrlTimeoutS)));
                    parts.Add(await ChatUrlFetch(u, cts.Token));
                }
                if (parts.Count == 1) page = parts[0];
                else
                {
                    var texts = parts.Where(p => !string.IsNullOrEmpty(p.Text)).Select(p =>
                        (string.IsNullOrEmpty(p.Title) ? "" : p.Title + "\n") + p.Text).ToList();
                    var err = parts.FirstOrDefault(p => p.Error != null && string.IsNullOrEmpty(p.Text))?.Error;
                    var title = parts.Select(p => p.Title).FirstOrDefault(t => !string.IsNullOrEmpty(t));
                    var url = string.Join(" ", parts.Select(p => p.Url).Where(u => !string.IsNullOrEmpty(u)));
                    var body = texts.Count == 0 ? null : string.Join("\n\n----\n\n", texts);
                    if (body != null && body.Length > ChatUrlMaxChars) body = body[..ChatUrlMaxChars].TrimEnd() + "…";
                    page = new ChatUrlPage(url, title, body, body == null ? err ?? "page had no readable text" : null, parts[^1].Status);
                }
            }
            if (msgId > 0) chatUrlPages[msgId] = page;
            try
            {
                var where = page.Url != null ? ChatUrlLogSafe(page.Url) : "(none)";
                Log("chaturl", page.Error != null
                    ? $"fetch {where} failed: {page.Error}"
                    : $"fetched {where} ({(page.Text?.Length ?? 0)} chars{(string.IsNullOrEmpty(page.Title) ? "" : ", title '" + Short(page.Title, 60) + "'")})");
            }
            catch { }
            return page;
        });
    }
}

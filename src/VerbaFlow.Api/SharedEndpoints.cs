using System.Net;
using VerbaFlow.Infrastructure.Services;

namespace VerbaFlow.Api;

/// <summary>
/// The page someone outside VerbaFlow opens from an emailed link to watch or download a recording. Outside the signed-in
/// group: the link itself is the permission, until it runs out or is stopped.
/// </summary>
public static class SharedEndpoints
{
    private const string Gone = "This link no longer works. It may have run out or been stopped, or the recording may have been deleted. Ask the person who sent it for a new one.";

    public static void MapSharedRecordings(this WebApplication app)
    {
        app.MapGet("/watch/{token}", async (HttpContext h, RecordingShares shares, string token) =>
        {
            Private(h);
            var r = await shares.ResolveAsync(token);
            if (r is null) return Results.Content(Page("Link not working", $"<p>{Gone}</p>"), "text/html; charset=utf-8", statusCode: 404);
            await shares.OpenedAsync(r, "page");
            var name = WebUtility.HtmlEncode(r.Item.Name);
            var src = $"/api/shared/{WebUtility.UrlEncode(token)}";
            var player = r.Video
                ? $"<video controls playsinline preload=\"metadata\" src=\"{src}\"></video>"
                : $"<audio controls preload=\"metadata\" src=\"{src}\"></audio>";
            var body = $"<h1>{name}</h1>{player}"
                + $"<p><a class=\"btn\" href=\"{src}?download=1\">Download the {(r.Video ? "video" : "recording")}</a></p>"
                + $"<p class=\"note\">Shared with you through VerbaFlow. This link works until {r.Share.Until:d MMMM yyyy}. Please do not pass it on.</p>";
            return Results.Content(Page(r.Item.Name, body), "text/html; charset=utf-8");
        });

        app.MapGet("/api/shared/{token}", async (HttpContext h, RecordingShares shares, string token, string? download) =>
        {
            Private(h);
            var save = download is "1" or "true";
            var r = await shares.ResolveAsync(token);
            if (r is null) return Results.NotFound(new { error = Gone });
            if (save) await shares.OpenedAsync(r, "download");
            var content = await shares.OpenAsync(r);
            return Results.Stream(content, r.ContentType, save ? SafeName(r) : null, enableRangeProcessing: true);
        });
    }

    private static void Private(HttpContext h)
    {
        h.Response.Headers.CacheControl = "private, no-store";
        h.Response.Headers["Referrer-Policy"] = "no-referrer";
        h.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        h.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static string SafeName(SharedRecording r)
    {
        var ext = Path.GetExtension(r.FileName);
        var bad = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").ToHashSet();
        var name = new string(r.Item.Name.Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim();
        return (name.Length == 0 ? "recording" : name.Length > 100 ? name[..100] : name) + ext;
    }

    private static string Page(string title, string body) => $$$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex, nofollow"><title>{{{WebUtility.HtmlEncode(title)}}} · VerbaFlow</title><link rel="icon" href="/logo.svg">
        <style>
        :root{--bg:#f4f6f9;--card:#fff;--text:#1d2433;--muted:#5d6676;--brand:#2453c7;--line:#dfe3ea}
        @media (prefers-color-scheme: dark){:root{--bg:#12151c;--card:#1b2029;--text:#e7eaf0;--muted:#a3abb9;--brand:#7aa2ff;--line:#2c3340}}
        body{margin:0;background:var(--bg);color:var(--text);font:16px/1.5 system-ui,-apple-system,"Segoe UI",sans-serif}
        header{display:flex;align-items:center;gap:10px;padding:12px 16px;border-bottom:1px solid var(--line);background:var(--card)}
        header b{color:var(--brand)} main{max-width:900px;margin:24px auto;padding:0 16px}
        .card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:20px}
        h1{font-size:1.3rem;margin:0 0 14px;overflow-wrap:anywhere} video,audio{width:100%;border-radius:8px;background:#000}
        audio{background:none} .btn{display:inline-block;background:var(--brand);color:#fff;padding:8px 16px;border-radius:6px;text-decoration:none}
        .note{color:var(--muted);font-size:.9rem}
        </style></head><body><header><img src="/logo.svg" alt="" width="28" height="28"><span>Verba<b>Flow</b></span></header>
        <main><div class="card">{{{body}}}</div></main></body></html>
        """;
}

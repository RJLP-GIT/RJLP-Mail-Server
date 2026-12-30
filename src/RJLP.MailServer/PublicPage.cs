using System.Net;

namespace RJLP.MailServer;

/// <summary>A small page for someone who is not signed in: no scripts, nothing loaded from elsewhere.</summary>
internal static class PublicPage
{
    public static string E(string text) => WebUtility.HtmlEncode(text);

    /// <summary>The body is HTML; whatever in it came from a person must already be encoded.</summary>
    public static IResult Show(HttpContext http, string title, string body, int status = 200)
    {
        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        return Results.Text($$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex"><title>{{E(title)}}</title>
            <style>body{font:16px/1.5 system-ui,sans-serif;max-width:34rem;margin:2rem auto;padding:0 1rem}
            input,select,textarea,button{font:inherit;padding:.4rem;max-width:100%}label{display:block;margin:.6rem 0}
            button{background:#1f4e9a;color:#fff;border:0;border-radius:.4rem;padding:.6rem 1.2rem}</style></head><body>
            <h1>{{E(title)}}</h1>{{body}}</body></html>
            """, "text/html; charset=utf-8", statusCode: status);
    }
}

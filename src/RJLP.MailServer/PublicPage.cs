using System.Net;

namespace RJLP.MailServer;

/// <summary>A small page for someone who is not signed in: no scripts, nothing loaded from elsewhere.</summary>
internal static class PublicPage
{
    public static string E(string text) => WebUtility.HtmlEncode(text);

    /// <summary>The organisation's name, logo and colours, as far as they have been set.</summary>
    public sealed record Brand(string Name, string Logo, string Accent, string Bar, string BarText);

    public static Brand BrandOf(Storage.MailStore store)
    {
        var organization = store.Organization();
        var look = store.Appearance();
        // The colours of the style the site uses, unless an administrator chose others.
        var (accent, bar) = look.Look switch
        {
            "roundcube" => ("#0a7cad", "#2f3a3f"), "firefox" => ("#0060df", "#f0f0f4"), "standard" => ("#0f6cbd", "#0f6cbd"),
            _ => ("#0072c6", "#0072c6")
        };
        if (look.Accent.Length > 0) accent = look.Accent;
        if (look.Suite.Length > 0) bar = look.Suite;
        return new Brand(organization.Company.Length > 0 ? organization.Company : organization.SiteName, store.Logo(), accent, bar, TextOn(bar));
    }

    // Dark writing on a light colour, white on a dark one.
    private static string TextOn(string colour)
    {
        int Part(int at) => Convert.ToInt32(colour.Substring(at, 2), 16);
        return 299 * Part(1) + 587 * Part(3) + 114 * Part(5) > 150_000 ? "#1f1f1f" : "#ffffff";
    }

    /// <summary>A page as a card under the organisation's name. The body is HTML, encoded as for <see cref="Show"/>.</summary>
    public static IResult Card(HttpContext http, Brand brand, string title, string body, int status = 200, bool wide = false)
    {
        var logo = brand.Logo.StartsWith("data:image/", StringComparison.Ordinal) ? $"<img src=\"{E(brand.Logo)}\" alt=\"\">" : "";
        var name = brand.Name.Length > 0 ? $"<span>{E(brand.Name)}</span>" : "";
        var head = logo.Length + name.Length > 0 ? $"<header>{logo}{name}</header>" : "";
        var style = CardStyle.Replace("ACCENT", brand.Accent).Replace("BARTEXT", brand.BarText).Replace("BAR", brand.Bar);
        return Page(http, title, style, $"<main{(wide ? " class=\"wide\"" : "")}>{head}<div class=\"content\"><h1>{E(title)}</h1>{body}</div></main>", status);
    }

    private const string CardStyle = """
        :root{color-scheme:light dark;--accent:ACCENT;--page:#eef1f5;--card:#fff;--text:#222;--muted:#666;--line:#d9dde3;--field:#fff}
        @media (prefers-color-scheme:dark){:root{--page:#141414;--card:#1f1f1f;--text:#ececec;--muted:#a8a8a8;--line:#3a3a3a;--field:#292929}}
        *{box-sizing:border-box}
        body{margin:0;padding:2rem 1rem;background:var(--page);color:var(--text);font:15px/1.5 "Segoe UI",system-ui,sans-serif}
        main{max-width:30rem;margin:0 auto;background:var(--card);border-radius:12px;overflow:hidden;box-shadow:0 2px 4px rgba(0,0,0,.08),0 12px 32px rgba(0,0,0,.10)}
        main.wide{max-width:52rem}
        header{display:flex;align-items:center;gap:.9rem;padding:1rem 1.75rem;background:BAR;color:BARTEXT;font-size:1.15rem;font-weight:600}
        header img{max-height:3rem;max-width:12rem;background:#fff;border-radius:6px;padding:.2rem}
        .content{padding:1.5rem 1.75rem 1.75rem}
        h1{font-size:1.45rem;line-height:1.25;margin:0 0 .5rem} h2{font-size:1rem;margin:0 0 .75rem}
        a{color:var(--accent)} .muted{color:var(--muted)}
        .columns{display:flex;flex-wrap:wrap;gap:2rem;margin-top:1.25rem;border-top:1px solid var(--line);padding-top:1.25rem}
        .columns>*{flex:1 1 18rem;min-width:0}
        .month{display:flex;justify-content:space-between;align-items:center;margin-bottom:.5rem}
        .month a,.month i{width:2rem;text-align:center;text-decoration:none;font-size:1.3rem;font-style:normal;opacity:1} .month i{opacity:.25}
        .days{display:grid;grid-template-columns:repeat(7,1fr);gap:.25rem;text-align:center}
        .days b{font-size:.75rem;color:var(--muted)}
        .days a,.days span{display:block;padding:.45rem 0;border-radius:8px;text-decoration:none}
        .days span{color:var(--muted);opacity:.45}
        .days a{background:color-mix(in srgb,var(--accent) 12%,transparent);font-weight:600}
        .days a:hover{background:color-mix(in srgb,var(--accent) 24%,transparent)}
        .days a[aria-current]{background:var(--accent);color:#fff}
        .slots{display:grid;grid-template-columns:repeat(auto-fill,minmax(4.5rem,1fr));gap:.4rem;max-height:14rem;overflow:auto;padding:2px;border:0;margin:0 0 1rem}
        .slots label{position:relative;margin:0}
        .slots input{position:absolute;opacity:0;width:100%;height:100%;margin:0;cursor:pointer}
        .slots span{display:block;text-align:center;padding:.4rem 0;border:1px solid var(--line);border-radius:8px;pointer-events:none}
        .slots input:hover+span{border-color:var(--accent)}
        .slots input:checked+span{background:var(--accent);border-color:var(--accent);color:#fff;font-weight:600}
        .slots input:focus-visible+span{outline:2px solid var(--accent);outline-offset:1px}
        label{display:block;margin:0 0 .75rem;font-weight:600;font-size:.9rem}
        input:not([type=radio]),textarea{display:block;width:100%;margin-top:.25rem;padding:.55rem .7rem;font:inherit;font-weight:400;color:var(--text);background:var(--field);border:1px solid var(--line);border-radius:8px}
        input:focus,textarea:focus{outline:2px solid var(--accent);outline-offset:-1px;border-color:transparent}
        button{width:100%;font:inherit;font-weight:600;background:var(--accent);color:#fff;border:0;border-radius:8px;padding:.7rem 1.2rem;cursor:pointer}
        button:hover{filter:brightness(1.1)}
        .error{background:#fde7e9;color:#8a1520;border-radius:8px;padding:.6rem .9rem}
        dl{display:grid;grid-template-columns:auto 1fr;gap:.25rem 1rem} dt{color:var(--muted)} dd{margin:0;overflow-wrap:anywhere}
        """;

    /// <summary>The body is HTML; whatever in it came from a person must already be encoded.</summary>
    public static IResult Show(HttpContext http, string title, string body, int status = 200) => Page(http, title,
        """
        body{font:16px/1.5 system-ui,sans-serif;max-width:34rem;margin:2rem auto;padding:0 1rem}
        input,select,textarea,button{font:inherit;padding:.4rem;max-width:100%}label{display:block;margin:.6rem 0}
        button{background:#1f4e9a;color:#fff;border:0;border-radius:.4rem;padding:.6rem 1.2rem}
        """, $"<h1>{E(title)}</h1>{body}", status);

    private static IResult Page(HttpContext http, string title, string style, string body, int status)
    {
        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        return Results.Text($$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex"><title>{{E(title)}}</title>
            <style>{{style}}</style></head><body>
            {{body}}</body></html>
            """, "text/html; charset=utf-8", statusCode: status);
    }
}

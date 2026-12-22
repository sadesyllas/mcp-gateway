using Microsoft.AspNetCore.Http.Features;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using MCPGateway.Configuration;
using Microsoft.AspNetCore.Http;

namespace MCPGateway.OAuth;

/// <summary>Shared shell for rendered browser responses only. Bodies contain trusted markup with escaped values.</summary>
internal static class PortalPage
{
    internal enum Step { Dashboard, Selection, Consent, Additional, Authorization, Direct, Updated, Cancelled, Logout, Recovery }

    // Original, noninteractive line icons. Each is paired with an explicit heading.
    private static string Icon(Step step) => step switch
    {
        Step.Dashboard => "M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z",
        Step.Selection => "M3 3h18v12H3zM7 21h10M12 15v6M7 7h3M7 11h6",
        Step.Consent => "M9 15l6-6m-5-2 2-2a5 5 0 0 1 7 7l-2 2m-3 3-2 2a5 5 0 0 1-7-7l2-2",
        Step.Additional => "M3 5h6c5 0 1 14 6 14h6m-4-4 4 4-4 3M3 19h4c4 0 3-14 8-14h6m-4-3 4 3-4 4",
        Step.Authorization => "M12 2 3 6v5q1 7 9 11 8-4 9-11V6zM9 11h6m-3-3v6",
        Step.Direct => "M9 4H3v16h18v-6M13 3h8v8M21 3 10 14",
        Step.Updated => "M8 4h13M8 12h13M8 20h13M3 4h.3M3 12h.3M3 20h.3",
        Step.Cancelled => "M6 6l12 12M6 18 18 6",
        Step.Logout => "M10 3H3v18h7M9 12h12m-5-5 5 5-5 5",
        Step.Recovery => "M3 4v6h6M3 10a9 9 0 1 1 2 8",
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };

    // A validated return can become stale on the shared origin. Its routing
    // surface excludes even /connections and static files. Render independently
    // of portal identity, callback data and any external resources.
    internal static Task RestartAsync(HttpContext http)
    {
        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
        if (string.Equals(http.Request.Host.Value, portal.Origin.Authority, StringComparison.OrdinalIgnoreCase))
            return RenderAsync(http, Step.Recovery, "Request expired or changed", "Start again",
                $"<section><p>This request is no longer available. Restart login in your client or visit Connections. Completed connections are retained.</p>{Manage}</section>", 400);

        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        http.Response.StatusCode = 400;
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers.ContentSecurityPolicy = $"default-src 'none'; frame-ancestors 'none'; base-uri 'none'; style-src 'nonce-{nonce}'";
        return http.Response.WriteAsync($$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Restart login · MCPGateway</title>
            <style nonce="{{nonce}}">
            body { font: 105%/1.5 system-ui,sans-serif; background: #f5f7fb; color: #172749; margin: 8vh auto; padding: 1rem; max-width: 29rem }
            main { background: white; padding: 1.5rem; border-radius: 1rem; border-top: 4px solid #ac4a17 }
            h1 { letter-spacing: -.04em; margin: 1rem 0 0 }
            </style></head>
            <body><main><strong>MCPGateway</strong><h1>Start again</h1>
            <p>This request is no longer available. Restart login in your client. Completed connections are retained.</p>
            </main></body></html>
            """, http.RequestAborted);
    }

    internal const string Manage = """<a class="button" href="/connections">Manage connections</a>""";

    internal static string Encode(string text) => HtmlEncoder.Default.Encode(text);

    internal static string DirectApplication(PortalDefinition portal, Guid id) =>
        portal.DirectApplications.TryGetValue(id, out var name)
            ? $"<bdi>{Encode(name)}</bdi><br><small dir=ltr>{id:D}</small>"
            : id.ToString("D");

    internal static string Client(PortalDefinition portal, InteractionStore.Pending pending) =>
        pending.ClientId is { } id ? "OAuth client " + Encode(id) : DirectApplication(portal, pending.Direct!.EntraApplicationId);

    internal static string Summary(string text) => text.Length == 0 ? "" :
        $"<div class=\"summary\" role=\"status\">{Encode(text)}</div>";

    internal static Task RenderAsync(HttpContext http, Step stage, string step, string title,
        string body, int status = 200, bool form = false)
    {
        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; " +
            "img-src 'self'; style-src 'self'";
        // A no-referrer document posts Origin: null. Keep same-origin POSTs
        // verifiable without forwarding callback paths, handles or query data.
        return http.Response.WriteAsync($"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="referrer" content="{(form ? "strict-origin" : "no-referrer")}">
            <title>{title} · MCPGateway connections</title>
            <link rel="icon" href="/art/mark.svg" referrerpolicy="no-referrer">
            <link rel="stylesheet" href="/art/portal.css" referrerpolicy="no-referrer">
            </head>
            <body class="{stage.ToString().ToLowerInvariant()}">
            <header><span><img src="/art/mark.svg" alt="" width="34" height="34" referrerpolicy="no-referrer">MCPGateway</span>
            <div>Portal <bdi>{Encode(portal.Origin.Authority)}</bdi></div></header>
            <main>
            <div class="heading">
            <svg aria-hidden="true" width="32" height="32" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                 stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="{Icon(stage)}"/></svg>
            <div><p class="eyebrow">{step}</p><h1>{title}</h1></div>
            </div>
            {body}
            </main></body></html>
            """, http.RequestAborted);
    }
}

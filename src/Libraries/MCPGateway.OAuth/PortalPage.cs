using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using MCPGateway.Configuration;
using Microsoft.AspNetCore.Http;

namespace MCPGateway.OAuth;

/// <summary>Shared shell for rendered browser responses only. Bodies contain trusted markup with escaped values.</summary>
internal static class PortalPage
{
    internal sealed record Art(string Recovery, bool Animated);

    // A validated return can become stale on the shared origin. Its routing
    // surface excludes even /connections and static files. Only trusted, built-in
    // vector markup is embedded here, with no identity or callback data.
    internal static Task RestartAsync(HttpContext http)
    {
        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
        if (string.Equals(http.Request.Host.Value, portal.Origin.Authority, StringComparison.OrdinalIgnoreCase))
            return RenderAsync(http, "mist", "Request expired or changed", "Start again",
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
            body { font: 110%/1.5 system-ui,sans-serif; background: #f3f6f7; color: #122f47; margin: 5vh auto; padding: 1rem; max-width: 28rem }
            svg { width: 100%; height: auto; border-radius: 1.35rem }
            @media (prefers-reduced-motion: no-preference) { #boat { animation: return 3s ease-out both } }
            @keyframes return { to { transform: translate(-34px,3px) } }
            </style></head>
            <body><main><strong>MCPGateway</strong><h1>Start again</h1>
            <div aria-hidden="true">{{http.RequestServices.GetRequiredService<Art>().Recovery}}</div>
            <p>This request is no longer available. Restart login in your client. Completed connections are retained.</p>
            </main></body></html>
            """, http.RequestAborted);
    }

    internal const string Manage = """<a class="button" href="/connections">Manage connections</a>""";

    internal static string Encode(string text) => HtmlEncoder.Default.Encode(text);

    internal static string Client(InteractionStore.Pending pending) =>
        pending.ClientId is { } id ? "OAuth client " + Encode(id) : $"Entra application {pending.Direct!.EntraApplicationId:D}";

    internal static string Summary(string text) => text.Length == 0 ? "" :
        $"<div class=\"summary\" role=\"status\">{Encode(text)}</div>";

    internal static Task RenderAsync(HttpContext http, string scene, string step, string title,
        string body, int status = 200, bool form = false)
    {
        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; " +
            "img-src 'self'; style-src 'self'; connect-src 'self'; script-src 'self' 'wasm-unsafe-eval'";
        var script = !http.RequestServices.GetRequiredService<Art>().Animated ? "" :
            """<script defer src="/art/scene.js" referrerpolicy="no-referrer"></script>""";
        // A no-referrer document posts Origin: null. Keep same-origin POSTs
        // verifiable without forwarding callback paths, handles or query data.
        return http.Response.WriteAsync($"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="referrer" content="{(form ? "strict-origin" : "no-referrer")}">
            <title>{title} · MCPGateway connections</title>
            <link rel="icon" href="/art/mark.svg" referrerpolicy="no-referrer">
            <link rel="stylesheet" href="/art/portal.css" referrerpolicy="no-referrer">
            {script}</head>
            <body class="{scene}">
            <header><span><img src="/art/mark.svg" alt="" width="34" height="34" referrerpolicy="no-referrer">MCPGateway</span>
            <div>Portal <bdi>{Encode(portal.Origin.Authority)}</bdi></div></header>
            <main>
            <div class="hero">
            <div><p class="eyebrow">{step}</p><h1>{title}</h1></div>
            <div class="scene" aria-hidden="true">
            <img src="/art/{scene}.svg" alt="" width="460" height="228" referrerpolicy="no-referrer">
            <canvas hidden data-scene="{scene}" width="920" height="456"></canvas></div>
            </div>
            {body}
            </main></body></html>
            """, http.RequestAborted);
    }
}

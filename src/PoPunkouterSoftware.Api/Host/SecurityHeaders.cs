namespace PoPunkouterSoftware.Api;

/// <summary>
/// Response security headers for every request, set in middleware because this app is
/// hosted on App Service and there is nowhere else for them to live.
///
/// <para>They used to live in <c>wwwroot/staticwebapp.config.json</c> — an Azure Static
/// Web Apps configuration file, in an app that has never been a Static Web App. Nothing
/// read it. The file declared a full CSP, <c>nosniff</c> and a Referrer-Policy, and looked
/// for all the world like the site was sending them; production sent none of the four.
/// A security control that exists only in an unread file is worse than no control, because
/// it stops anyone from noticing the gap.</para>
///
/// <para>The CSP is strict on scripts on purpose: <c>script-src 'self' 'wasm-unsafe-eval'</c>
/// with no <c>'unsafe-inline'</c>, which is why App.razor's boot and Blazor-hook scripts are
/// external files (js/app-boot.js, js/blazor-hooks.js) rather than inline blocks. Adding an
/// inline &lt;script&gt; anywhere in the host page will now silently stop executing — move it
/// to a file under wwwroot/js instead. <c>'wasm-unsafe-eval'</c> is required by the Blazor
/// WebAssembly runtime; <c>style-src</c> keeps <c>'unsafe-inline'</c> because Radzen and
/// Blazor both write inline style attributes.</para>
/// </summary>
internal static class SecurityHeaders
{
    private const string ContentSecurityPolicy =
        "default-src 'self'; " +
        "base-uri 'self'; " +
        "object-src 'none'; " +
        "frame-ancestors 'none'; " +
        "form-action 'self'; " +
        // The /global pages show screenshots straight from the (public) Po repos on GitHub instead
        // of keeping a second copy of ~900 captures here.
        "img-src 'self' data: blob: https://raw.githubusercontent.com https://media.githubusercontent.com; " +
        "font-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "script-src 'self' 'wasm-unsafe-eval'; " +
        "worker-src 'self' blob:; " +
        "manifest-src 'self'; " +
        // blob: — three.js GLTFLoader decodes a .glb's embedded textures with fetch(blob:...) (ImageBitmapLoader),
        // which connect-src governs; without it every UNITE skin rendered untextured grey.
        "connect-src 'self' blob:";

    /// <summary>
    /// Development only: <c>dotnet watch</c> (scripts/run-dev.ps1) injects a browser-refresh script that opens a
    /// websocket to localhost on a random port. Without this every page logged a CSP console error while developing,
    /// which hid real errors (UI audit 2026-12-01). Production and Testing keep <see cref="ContentSecurityPolicy"/>.
    /// </summary>
    private const string DevelopmentContentSecurityPolicy =
        ContentSecurityPolicy + " ws://localhost:* wss://localhost:*";

    /// <summary>The UNITE live player's physics worker (wwwroot/js/unite/unite-worker.js).</summary>
    internal const string UniteWorkerPath = "/js/unite/unite-worker.js";

    /// <summary>THE PLAYGROUND's multi-agent MuJoCo physics worker (wwwroot/js/unite/unite-playground-worker.js).</summary>
    internal const string UnitePlaygroundWorkerPath = "/js/unite/unite-playground-worker.js";

    /// <summary>
    /// The one looser policy: MuJoCo's WASM bindings (Embind) build their call thunks with <c>new Function</c>,
    /// so the physics worker needs <c>'unsafe-eval'</c>. A dedicated worker takes its CSP from its own script's
    /// response, not the page's, so this applies inside the worker only: no DOM, no page, no other script.
    /// Every page keeps the strict policy above.
    /// </summary>
    internal const string UniteWorkerContentSecurityPolicy =
        "default-src 'none'; " +
        "script-src 'self' 'wasm-unsafe-eval' 'unsafe-eval'; " +
        "connect-src 'self'";

    internal static WebApplication UseSecurityHeaders(this WebApplication app)
    {
        var pagePolicy = app.Environment.IsDevelopment() ? DevelopmentContentSecurityPolicy : ContentSecurityPolicy;
        app.Use(async (ctx, next) =>
        {
            var headers = ctx.Response.Headers;
            var reqPath = ctx.Request.Path.Value;
            headers["Content-Security-Policy"] =
                string.Equals(reqPath, UniteWorkerPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(reqPath, UnitePlaygroundWorkerPath, StringComparison.OrdinalIgnoreCase)
                    ? UniteWorkerContentSecurityPolicy
                    : pagePolicy;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            // frame-ancestors above is the modern control; this is the fallback for
            // anything that still honours only the legacy header. DENY, not SAMEORIGIN:
            // nothing in this app frames anything.
            headers["X-Frame-Options"] = "DENY";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            headers["X-Permitted-Cross-Domain-Policies"] = "none";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            if (ctx.Request.Path.StartsWithSegments("/lib/unite", StringComparison.OrdinalIgnoreCase))
            {
                // Version-pinned MuJoCo/ORT/Three WASM bundles (~17 MB): cache immutably so repeat visits transfer 0 B.
                headers.TryAdd("Cache-Control", "public, max-age=31536000, immutable");
            }
            // X-Powered-By is NOT removed here on purpose: on App Service (Windows) IIS
            // appends it downstream of this pipeline, so a middleware Remove() is a no-op
            // that reads like a fix. web.config strips it at the server level instead.

            await next();
        });

        return app;
    }
}

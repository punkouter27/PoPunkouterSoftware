using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// NET_RULES §3 auth:
///   "Use FakeAuthHandler driven by X-Fake-User and X-Fake-Roles headers."
///   "FakeAuthHandler MUST throw an InvalidOperationException if initialized in a Production environment."
///
/// Reads two request headers:
///   X-Fake-User           — the username (any non-empty string; absent = anonymous "guest")
///   X-Fake-Roles          — comma-separated roles (e.g. "management,reader")
///
/// The handler is registered in Program.cs ONLY for non-Production environments
/// (Development, Testing). The constructor guard ensures the misuse is loud and
/// immediate: spinning the handler up in Production is a deployment error that
/// must never silently default-open mutating endpoints.
/// </summary>
public sealed class FakeAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "Fake";

    public const string UserHeader = "X-Fake-User";
    public const string RolesHeader = "X-Fake-Roles";

    public const string AnonymousUser = "guest";

    public const string ManagementRole = "management";

    internal static bool CanUseLocalFleet(HttpContext context, IHostEnvironment environment)
    {
        var host = context.Request.Host.Host;
        var loopbackHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim('[', ']'), out var hostAddress) && IPAddress.IsLoopback(hostAddress));
        var remote = context.Connection.RemoteIpAddress;
        var path = context.Request.Path;
        return environment.IsDevelopment()
            && remote is not null && IPAddress.IsLoopback(remote)
            && loopbackHost
            && !context.Request.Headers.ContainsKey("Forwarded")
            && !context.Request.Headers.ContainsKey("X-Forwarded-For")
            && !context.Request.Headers.ContainsKey("X-Forwarded-Host")
            // Owner's decision 2026-12-01: on localhost nothing needs Microsoft sign-in, pages and actions alike.
            // Writes still need the same-origin X-Management-Request header (RequireSameOrigin), so another site open
            // in the same browser cannot drive the local app. The sign-in routes stay reachable.
            && !path.StartsWithSegments("/auth");
    }

    public FakeAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IHostEnvironment environment)
        : base(options, logger, encoder)
    {
        // Guardrail: throw on accidental Production use. The handler is
        // wired only in Development/Testing, but a misconfigured environment
        // name (typo, missing ASPNETCORE_ENVIRONMENT) is the kind of bug
        // we want to catch at startup, not after a successful bypass.
        if (environment.IsProduction())
        {
            throw new InvalidOperationException(
                $"{nameof(FakeAuthHandler)} is for development and testing only. " +
                $"Refusing to initialize in environment '{environment.EnvironmentName}'. " +
                $"For Production, remove the FakeAuth scheme registration from Program.cs.");
        }
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(UserHeader, out var explicitUser) || string.IsNullOrWhiteSpace(explicitUser))
        {
            if (!CanUseLocalFleet(Context, Context.RequestServices.GetRequiredService<IHostEnvironment>()))
                return Task.FromResult(AuthenticateResult.NoResult());

            var localIdentity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "Local fleet"), new Claim(ClaimTypes.Role, LocalFleetAccess.Role)],
                SchemeName);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(localIdentity), SchemeName)));
        }

        var user = AnonymousUser;
        var roles = new List<string>();

        if (Request.Headers.TryGetValue(UserHeader, out var userHeader) && !string.IsNullOrWhiteSpace(userHeader))
        {
            user = userHeader.ToString();
        }

        if (Request.Headers.TryGetValue(RolesHeader, out var rolesHeader) && !string.IsNullOrWhiteSpace(rolesHeader))
        {
            roles.AddRange(rolesHeader
                .ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, user),
            new(ClaimTypes.NameIdentifier, user),
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

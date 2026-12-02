using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using PoPunkouterSoftware.Api;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Integration;

internal static class SessionTestClient
{
    private const string SessionScheme = "PoPunkouterSoftware.Session";
    internal static HttpClient CreateSignedInClient(this WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(SessionScheme);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "test@example.invalid")],
            SessionScheme);
        var cookie = options.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(identity),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) },
            SessionScheme));
        client.DefaultRequestHeaders.Add("Cookie", $"{options.Cookie.Name}={cookie}");
        return client;
    }
}

public class MicrosoftAuthenticationTests
{
    private sealed class TestRemoteAddressFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                context.Connection.RemoteIpAddress = context.Request.Headers.ContainsKey("X-Test-Remote")
                    ? IPAddress.Parse("192.0.2.1") : IPAddress.Loopback;
                await following(context);
            });
            next(app);
        };
    }

    private static async Task DevelopmentLoopback_CanBrowseFleetWithoutMicrosoftSignIn()
    {
        await using var app = new ManagementGateApp(environment: "Development")
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestRemoteAddressFilter>()));
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        // Owner's decision 2026-12-01: on localhost nothing needs Microsoft sign-in.
        var home = await client.GetStringAsync("/");
        home.Should().Contain(">Unite<").And.Contain("Local fleet")
            .And.Contain("href=\"/azure\"").And.NotContain("Sign out").And.NotContain("Sign in with Microsoft");
        (await client.GetAsync("/global")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/global/fleet")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/azure")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/global/summary")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/signins")).StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
        var behaviourWithoutHeader = await client.PostAsJsonAsync("/api/global/behaviours/r1_walk/stop", new { });
        behaviourWithoutHeader.StatusCode.Should().Be(HttpStatusCode.Forbidden, "writes still need the same-origin header");
        var trainingWithoutHeader = await client.PostAsJsonAsync("/api/global/train/local",
            new LocalTrainRequest { Jobs = [] }, GlobalJsonContext.Default.LocalTrainRequest);
        trainingWithoutHeader.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Add("X-Management-Request", "1");
        var training = await client.PostAsJsonAsync("/api/global/train/local",
            new LocalTrainRequest { Jobs = [] }, GlobalJsonContext.Default.LocalTrainRequest);
        training.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var cloud = await client.PostAsJsonAsync("/api/global/train/cloud",
            new CloudTrainRequest { Action = "status" }, GlobalJsonContext.Default.CloudTrainRequest);
        cloud.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    private static async Task LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments(
        string environment, string baseAddress, bool remote, bool forwarded)
    {
        await using var app = new ManagementGateApp(environment: environment)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestRemoteAddressFilter>()));
        using var client = app.CreateClient(new() { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });
        if (remote)
            client.DefaultRequestHeaders.Add("X-Test-Remote", "1");
        if (forwarded)
            client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1");

        (await client.GetAsync("/api/global/summary")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Add("X-Management-Request", "1");
        var training = await client.PostAsJsonAsync("/api/global/train/local",
            new LocalTrainRequest { Jobs = [] }, GlobalJsonContext.Default.LocalTrainRequest);
        training.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task PrivateEndpoints_RejectAnonymousRequests(string path, bool post = false)
    {
        await using var app = new ManagementGateApp();
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });
        var response = post ? await client.PostAsync(path, null) : await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Location.Should().BeNull();
    }

    private static async Task PrivatePages_RedirectToMicrosoft_WhilePortfolioStaysPublic(string path)
    {
        await using var app = new ManagementGateApp();
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });
        var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        response.Headers.Location!.OriginalString.Should().Contain("/signin");
        // The app's sign-in page: the title and exactly one button, which carries the return path to Microsoft.
        var signIn = await client.GetAsync(response.Headers.Location);
        signIn.StatusCode.Should().Be(HttpStatusCode.OK);
        var signInHtml = await signIn.Content.ReadAsStringAsync();
        signInHtml.Should().Contain("<h1>PoPunkouterSoftware</h1>");
        System.Text.RegularExpressions.Regex.Count(signInHtml, "Sign in with Microsoft</a>").Should().Be(1);
        signInHtml.Should().Contain("/auth/login/microsoft?returnUrl=" + Uri.EscapeDataString(path));
        (await client.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.OK);
        using var signedIn = app.CreateSignedInClient();
        var page = await signedIn.GetAsync(path);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await page.Content.ReadAsStringAsync()).Should().Contain("Sign out");
    }

    // The signed-in test session is test@example.invalid (SessionTestClient above).
    private static async Task Session_IsHonouredOnlyForTheOwner(string ownerEmail, bool allowed)
    {
        await using var app = new ManagementGateApp(new() { ["MicrosoftAuth:OwnerEmail"] = ownerEmail });
        using var client = app.CreateSignedInClient();

        foreach (var api in new[] { "/api/global/summary", "/api/global/queue", "/api/signins", "/api/diag/report" })
        {
            var response = await client.GetAsync(api);
            if (allowed)
                response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized, api);
            else
                response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, api);
        }

        foreach (var page in new[] { "/azure", "/users", "/global", "/global/behaviours" })
        {
            var response = await client.GetAsync(page);
            response.StatusCode.Should().Be(allowed ? HttpStatusCode.OK : HttpStatusCode.Redirect, page);
        }

        // A refused account sees the public site exactly as a signed-out visitor does.
        var home = await client.GetStringAsync("/");
        if (allowed)
            home.Should().Contain("Sign out").And.Contain("href=\"/global/discover\"");
        else
            home.Should().Contain("Sign in with Microsoft").And.NotContain("href=\"/global/discover\"")
                .And.NotContain("href=\"/azure\"").And.NotContain("href=\"/users\"");
    }

    private static async Task Production_WithNoOwnerConfigured_RefusesEverySession()
    {
        await using var app = new ManagementGateApp(new() { ["MicrosoftAuth:OwnerEmail"] = "" }, environment: "Production");
        using var client = app.CreateSignedInClient();

        (await client.GetAsync("/api/global/summary")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/azure")).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    private static async Task SignedOutHome_OffersSignIn_AndHidesTheOwnerPages()
    {
        await using var app = new ManagementGateApp();
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var home = await client.GetStringAsync("/");

        home.Should().Contain("Sign in with Microsoft");
        home.Should().NotContain("po-header__link");
    }

    private static async Task SignOut_RequiresAntiforgeryToken()
    {
        await using var app = new ManagementGateApp();
        using var client = app.CreateSignedInClient();
        (await client.PostAsync("/auth/logout", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var html = await client.GetStringAsync("/");
        var token = System.Text.RegularExpressions.Regex.Match(html,
            "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        token.Should().NotBeEmpty();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = System.Net.WebUtility.HtmlDecode(token),
        });
        var logout = await client.PostAsync("/auth/logout", content);
        logout.StatusCode.Should().Be(HttpStatusCode.Redirect);
        logout.Headers.GetValues("Set-Cookie").Should().Contain(value => value.Contains("PoPunkouterSoftware.Auth=;", StringComparison.Ordinal));
    }

    private static async Task MicrosoftLogin_UsesCodeAndPkce_AndRejectsExternalReturnUrl()
    {
        await using var app = new ManagementGateApp(new()
        {
            ["MicrosoftAuth:ClientId"] = "test-client",
            ["MicrosoftAuth:ClientSecret"] = "test-only-not-a-real-secret",
        }).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
                options.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = "https://login.microsoftonline.com/common/v2.0",
                    AuthorizationEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
                    TokenEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/token",
                })));
        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var response = await client.GetAsync("/auth/login/microsoft?returnUrl=https://example.invalid");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = response.Headers.Location!.OriginalString;
        location.Should().StartWith("https://login.microsoftonline.com/")
            .And.Contain("response_type=code").And.Contain("code_challenge_method=S256");
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(response.Headers.Location.Query);
        var options = app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(OpenIdConnectDefaults.AuthenticationScheme);
        options.StateDataFormat.Unprotect(query["state"])!.RedirectUri.Should().Be("/");
    }

    [Fact]
    public async Task MicrosoftAuthenticationTests_Group01()
    {
        await Step.RunAsync("DevelopmentLoopback_CanBrowseFleetWithoutMicrosoftSignIn", () => DevelopmentLoopback_CanBrowseFleetWithoutMicrosoftSignIn());
        await Step.RunAsync("LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments", () => LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments("Development", "http://localhost", true, false));
        await Step.RunAsync("LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments", () => LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments("Development", "http://example.invalid", false, false));
        await Step.RunAsync("LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments", () => LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments("Development", "http://localhost", false, true));
        await Step.RunAsync("LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments", () => LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments("Testing", "http://localhost", false, false));
        await Step.RunAsync("LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments", () => LocalFleetAccess_RejectsRemoteProxyNonLocalHostAndOtherEnvironments("Production", "http://localhost", false, false));
        await Step.RunAsync("PrivateEndpoints_RejectAnonymousRequests", () => PrivateEndpoints_RejectAnonymousRequests("/api/signins"));
        await Step.RunAsync("PrivateEndpoints_RejectAnonymousRequests", () => PrivateEndpoints_RejectAnonymousRequests("/api/diag/report"));
        await Step.RunAsync("PrivateEndpoints_RejectAnonymousRequests", () => PrivateEndpoints_RejectAnonymousRequests("/api/diag/summary"));
        await Step.RunAsync("PrivateEndpoints_RejectAnonymousRequests", () => PrivateEndpoints_RejectAnonymousRequests("/hubs/refresh/negotiate", true));
        await Step.RunAsync("PrivateEndpoints_RejectAnonymousRequests", () => PrivateEndpoints_RejectAnonymousRequests("/api/diag/cancel-refresh", true));
    }

    [Fact]
    public async Task MicrosoftAuthenticationTests_Group02()
    {
        await Step.RunAsync("PrivatePages_RedirectToMicrosoft_WhilePortfolioStaysPublic", () => PrivatePages_RedirectToMicrosoft_WhilePortfolioStaysPublic("/azure"));
        await Step.RunAsync("PrivatePages_RedirectToMicrosoft_WhilePortfolioStaysPublic", () => PrivatePages_RedirectToMicrosoft_WhilePortfolioStaysPublic("/users"));
        await Step.RunAsync("Session_IsHonouredOnlyForTheOwner", () => Session_IsHonouredOnlyForTheOwner("TEST@example.invalid", true));
        await Step.RunAsync("Session_IsHonouredOnlyForTheOwner", () => Session_IsHonouredOnlyForTheOwner("someone-else@example.invalid, TEST@example.invalid", true));
        await Step.RunAsync("Session_IsHonouredOnlyForTheOwner", () => Session_IsHonouredOnlyForTheOwner("someone-else@example.invalid", false));
    }

    [Fact]
    public async Task MicrosoftAuthenticationTests_Group03()
    {
        await Step.RunAsync("Production_WithNoOwnerConfigured_RefusesEverySession", () => Production_WithNoOwnerConfigured_RefusesEverySession());
        await Step.RunAsync("SignedOutHome_OffersSignIn_AndHidesTheOwnerPages", () => SignedOutHome_OffersSignIn_AndHidesTheOwnerPages());
    }

    [Fact]
    public async Task MicrosoftAuthenticationTests_Group04()
    {
        await Step.RunAsync("SignOut_RequiresAntiforgeryToken", () => SignOut_RequiresAntiforgeryToken());
        await Step.RunAsync("MicrosoftLogin_UsesCodeAndPkce_AndRejectsExternalReturnUrl", () => MicrosoftLogin_UsesCodeAndPkce_AndRejectsExternalReturnUrl());
    }

}

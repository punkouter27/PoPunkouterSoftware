using FluentValidation;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Shared;
using Radzen;

// SOLID: Single Responsibility — this file only wires WASM DI and starts the host.
// GoF:   Builder — WebAssemblyHostBuilder assembles the WASM app before Run().

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthenticationStateDeserialization();

// ─── HttpClient + management header & retry pipeline ────────────────────────
builder.Services.AddScoped(_ =>
{
    var retryHandler = new TransientRetryHandler { InnerHandler = new HttpClientHandler() };
    var managementHandler = new ManagementRequestHandler { InnerHandler = retryHandler };
    return new HttpClient(managementHandler)
    {
        BaseAddress = new Uri(builder.HostEnvironment.BaseAddress),
        Timeout = TimeSpan.FromMinutes(5),
    };
});
builder.Services.AddScoped<PortfolioApiClient>();
builder.Services.AddScoped<BrowserStorageService>();
// The helper on the owner's PC (scripts/global/local_helper.py) that the /global pages call for
// the things Azure cannot do: open an editor, launch training, refresh the snapshot.
builder.Services.AddScoped<LocalHelperClient>();
// Registered one by one, never by assembly scan: the published WASM bundle is trimmed, and a scan
// reaches each validator only through reflection, so the trimmer dropped SignInSearchFilterValidator's
// constructor and /users rendered nothing in production ("NoConstructorMatch"). A generic registration
// tells the trimmer to keep the constructor.
builder.Services.AddScoped<IValidator<SignInSearchFilter>, SignInSearchFilterValidator>();
builder.Services.AddScoped<IValidator<AiTriageAdHocRequest>, AiTriageAdHocRequestValidator>();
builder.Services.AddScoped<IValidator<UniteBehaviourEditRequest>, UniteBehaviourEditRequestValidator>();

// ─── Radzen UI services ───────────────────────────────────────────────────────
builder.Services.AddRadzenComponents();   // registers DialogService and NotificationService
builder.Services.AddScoped<DialogNotificationHelper>();
builder.Services.AddScoped<ClipboardService>();

var host = builder.Build();

await host.RunAsync();

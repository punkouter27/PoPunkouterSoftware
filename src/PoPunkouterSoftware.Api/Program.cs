using FluentValidation;
using Azure.Core;
using Azure.Identity;
using Azure.ResourceManager;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using PoPunkouterSoftware.Api;
using PoPunkouterSoftware.Infrastructure;
using Radzen;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Events;

// ─── Bootstrap Serilog early so startup errors are captured ──────────────────
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console(formatProvider: System.Globalization.CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    PoPunkouterSoftware.Shared.UniteSandbox.ThrowIfProduction(builder.Environment.IsProduction());
    ThreadPool.GetMinThreads(out var minWorkerThreads, out var minCompletionPortThreads);
    ThreadPool.SetMinThreads(
        Math.Max(minWorkerThreads, builder.Configuration.GetValue("ThreadPool:MinWorkerThreads", 32)),
        Math.Max(minCompletionPortThreads, builder.Configuration.GetValue("ThreadPool:MinCompletionPortThreads", 32)));

    // Single trusted proxy hop (Azure App Service front end) for accurate client IP & HTTPS scheme.
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = 1;
    });

    // ─── Azure credential & Key Vault — default to shared PoShared vault unless overridden ───
    // In Development, go straight to Environment / Azure CLI (`az login` per scripts/run-dev.ps1)
    // instead of waiting 60-120s for ManagedIdentity / VisualStudio / broker probes that never apply on a dev PC.
    TokenCredential azureCredential = new DefaultAzureCredential(builder.Environment.IsDevelopment()
        ? new DefaultAzureCredentialOptions
        {
            ExcludeManagedIdentityCredential = true,
            ExcludeWorkloadIdentityCredential = true,
            ExcludeVisualStudioCredential = true,
            ExcludeVisualStudioCodeCredential = true,
            ExcludeAzurePowerShellCredential = true,
            ExcludeAzureDeveloperCliCredential = true,
            ExcludeInteractiveBrowserCredential = true,
        }
        : new DefaultAzureCredentialOptions());

    // Skipped under the "Testing" environment so integration/E2E runs are hermetic
    // and never bind to (or leak secrets from) the real shared vault.
    var kvUriStr = PoPlatform.ResolveKeyVaultUri(builder.Configuration);
    if (!builder.Environment.IsTestRun() && !string.IsNullOrWhiteSpace(kvUriStr))
    {
        try
        {
            builder.Configuration.AddAzureKeyVault(
                new Uri(kvUriStr),
                azureCredential,
                new AppKeyVaultSecretManager());
        }
        catch (Exception ex)
        {
            // Non-fatal: Key Vault unavailable without managed identity / az login
            Log.Warning("Key Vault at {Uri} could not be reached — continuing without it. Reason: {Reason}", kvUriStr, ex.Message);
        }
    }

    // ─── Logging, telemetry, error handling (Host/Observability.cs) ──────────
    var aiConnectionString = PoPlatform.ResolveAppInsightsConnectionString(builder.Configuration);
    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddProblemDetails();
    // Validators by type, not an assembly scan: the same explicit list as the Client (trim-safe, greppable).
    builder.Services.AddScoped<IValidator<PoPunkouterSoftware.Shared.UniteBehaviourEditRequest>, PoPunkouterSoftware.Shared.UniteBehaviourEditRequestValidator>();
    builder.Services.AddScoped<IValidator<PoPunkouterSoftware.Shared.TrainingRunRegisterRequest>, PoPunkouterSoftware.Shared.TrainingRunRegisterRequestValidator>();
    builder.Services.AddScoped<IValidator<PoPunkouterSoftware.Shared.ModelPrimitiveRequest>, PoPunkouterSoftware.Shared.ModelPrimitiveRequestValidator>();
    builder.Services.AddScoped<IValidator<PoPunkouterSoftware.Shared.ModelGenerateRequest>, PoPunkouterSoftware.Shared.ModelGenerateRequestValidator>();
    builder.Services.AddScoped<IValidator<PoPunkouterSoftware.Shared.ModelPreviewMjcfRequest>, PoPunkouterSoftware.Shared.ModelPreviewMjcfRequestValidator>();
    builder.Services.AddScoped<IValidator<PoPunkouterSoftware.Shared.ModelPreviewPresetRequest>, PoPunkouterSoftware.Shared.ModelPreviewPresetRequestValidator>();
    builder.Services.AddScoped<IValidator<PoPunkouterSoftware.Shared.ModelCustomCreateRequest>, PoPunkouterSoftware.Shared.ModelCustomCreateRequestValidator>();
    builder.Services.AddScoped<IValidator<PoPunkouterSoftware.Shared.WipeAllRequest>, PoPunkouterSoftware.Shared.WipeAllRequestValidator>();
    builder.AddAppLogging();

    // ─── .NET 10 TimeProvider abstraction — enables testable time ────────────
    builder.Services.AddSingleton(TimeProvider.System);

    builder.AddAppTelemetry(aiConnectionString);

    // ─── OpenAPI / Scalar ────────────────────────────────────────────
    builder.Services.AddOpenApi();

    builder.WebHost.UseStaticWebAssets();

    builder.Services.AddRazorComponents()
        .AddInteractiveWebAssemblyComponents()
        .AddAuthenticationStateSerialization();

    builder.Services.AddRadzenComponents();

    // NOTE: No CORS. This is a single-origin Blazor Web App — the WASM client is
    // served from this same host (see MapStaticAssets + MapRazorComponents below),
    // so there is no cross-origin caller to authorize. Adding CORS here would be
    // dead configuration and needless attack surface.

    builder.AddMicrosoftAuthentication();

    // ─── Named HttpClients — which get resilience and which deliberately do not ───
    builder.Services.AddAppHttpClients(builder.Configuration);

    // ─── Azure report analysis + Blob persistence ─────────────────────────────
    // Shared credential and ArmClient registered as Singletons so every service
    // and endpoint reuses the same credential chain walk instead of re-initialising
    // DefaultAzureCredential on every scan or control action.
    builder.Services.AddSingleton(azureCredential);
    builder.Services.AddSingleton<ArmClient>(sp =>
        new ArmClient(sp.GetRequiredService<TokenCredential>()));

    builder.Services.AddSingleton<AzureReportStore>();
    builder.Services.AddSingleton<UptimeSampleStore>();
    // The GLOBAL snapshot written by scripts/global. App_Data is under the content root, so
    // these files are never served statically; /api/global/* is the only way in.
    builder.Services.AddSingleton(sp => new PoPunkouterSoftware.Infrastructure.GlobalDataStore(
        Path.Combine(sp.GetRequiredService<IWebHostEnvironment>().ContentRootPath, "App_Data", "global"))
    {
        CloudCreatures = sp.GetRequiredService<PoPunkouterSoftware.Infrastructure.UniteCloudCreatures>(),
        CloudBrains = sp.GetRequiredService<PoPunkouterSoftware.Infrastructure.UniteCloudBrains>(),
    });
    // Models made on the Azure site live in the blob store (stpobrains/creatures), built by the UNITE tools service.
    builder.Services.AddSingleton<PoPunkouterSoftware.Infrastructure.UniteCloudCreatures>();
    // Brains marked Complete on the Azure site are listed in the brain store's own index (stpobrains/brains/_index).
    builder.Services.AddSingleton<PoPunkouterSoftware.Infrastructure.UniteCloudBrains>();
    builder.Services.AddSingleton<UniteToolsClient>();
    // The UNITE live player reads brains from the private brain store (stpobrains) with the site identity.
    builder.Services.AddSingleton<PoPunkouterSoftware.Infrastructure.UniteBrainStore>();
    // The owner's behaviour records (UniteBehaviours table): writable from Azure and from the laptop alike.
    builder.Services.AddSingleton<PoPunkouterSoftware.Infrastructure.UniteBehaviourStore>();
    // The UNITE history log (UniteEvents table): exports, deletes and copies of deleted rows, for /global/history.
    builder.Services.AddSingleton<PoPunkouterSoftware.Infrastructure.UniteEventLog>();
    builder.Services.AddSingleton<UniteHistoryService>();
    builder.Services.AddSingleton<LocalTrainingService>();
    // A behaviour change starts a factory check on the PC, so Next in line shows it at once (owner, 2026-12-16).
    builder.Services.AddSingleton<FactoryCheckRunner>();
    builder.Services.AddSingleton<GcpTrainingService>();
    builder.Services.AddSingleton<PoPunkouterSoftware.Infrastructure.UniteRunArchive>();
    builder.Services.AddSingleton<PoPunkouterSoftware.Infrastructure.UniteFactoryCloudStore>();
    builder.Services.AddSingleton<BehaviourLaptopTrainer>();
    builder.Services.AddSingleton<BenchmarkService>();
    builder.Services.AddSingleton<BehaviourSkillGenerator>();
    builder.Services.AddSingleton<AppRepoScanner>();
    builder.Services.AddSingleton<TrainingRunRegistry>();
    builder.Services.AddSingleton<ModelImporter>();
    builder.Services.AddSingleton<ModelPrimitiveGenerator>();
    builder.Services.AddSingleton<PlaygroundStore>();
    builder.Services.AddSingleton<UniteUploadStaging>();
    builder.Services.AddSingleton<BehaviourPublisher>();
    builder.Services.AddSingleton<BrainRepoExporter>();
    builder.Services.AddSingleton<TrainingWiper>();
    builder.Services.AddSingleton<UniteInventoryService>();
    builder.Services.AddSingleton<DeployedPackagesService>();
    builder.Services.AddTransient<AzureReportService>();
    builder.Services.AddTransient<DowntimeDiagnosisService>();
    builder.Services.AddSingleton<ServicePingerService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ServicePingerService>());
    builder.Services.AddSingleton<HubRateLimitFilter>();
    builder.Services.AddSignalR(o => o.AddFilter<HubRateLimitFilter>());
    builder.Services.AddSingleton<ReportRefreshRunner>();
    builder.Services.AddSingleton<AiTriageService>();
    builder.Services.AddSingleton<AlertNotifier>();
    builder.Services.AddAppRateLimits(builder.Configuration);
    // Singleton: LogsQueryClient walks the credential chain on construction, and /users is a
    // live read on every page load. Reused instance, one chain walk for the lifetime of the app.
    builder.Services.AddSingleton<SignInQueryService>();
    // /api/diag's live probes of every outside service without a health check of its own.
    builder.Services.AddSingleton<ExternalServiceProbes>();
    // One round of checks (health checks + probes) shared by /health and /api/diag, kept 60 s.
    builder.Services.AddSingleton(sp => new DiagSnapshotCache(
        ct => sp.GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>().CheckHealthAsync(ct),
        ct => sp.GetRequiredService<ExternalServiceProbes>().RunAsync(ct),
        sp.GetRequiredService<TimeProvider>()));

    // ─── Health checks (NET_RULES §3) ─────────────────────────────────────────
    // One check per external dependency, each performing the real operation the app
    // depends on with the app's own credential. AzureInventory is not a dependency probe
    // but a data-truth probe: it is the only check that can see the failure where every
    // dependency answers correctly and the inventory is empty anyway.
    var externalKvTags = new[] { "external", "kv" };
    var externalStorageTags = new[] { "external", "storage" };
    var dataTags = new[] { "data" };
    var externalTelemetryTags = new[] { "external", "telemetry" };
    // Each check has its own timeout, so one slow dependency cannot hold the shared round (DiagSnapshotCache);
    // a timed-out or crashed check reports Degraded, keeping the "no check returns Unhealthy" rule (HealthEndpoints.cs).
    var checkTimeout = DiagSnapshotCache.CheckTimeout;
    var degraded = Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded;
    builder.Services.AddHealthChecks()
        .AddCheck<KeyVaultHealthCheck>("KeyVault", failureStatus: degraded, tags: externalKvTags, timeout: checkTimeout)
        .AddCheck<TableStorageHealthCheck>("TableStorage", failureStatus: degraded, tags: externalStorageTags, timeout: checkTimeout)
        .AddCheck<AzureInventoryHealthCheck>("AzureInventory", failureStatus: degraded, tags: dataTags, timeout: checkTimeout)
        .AddCheck<AppInsightsHealthCheck>("ApplicationInsights", failureStatus: degraded, tags: externalTelemetryTags, timeout: checkTimeout);

    var jsonCompressionMimeTypes = new[] { "application/json" };
    builder.Services.AddResponseCompression(o =>
    {
        o.EnableForHttps = true;
        o.MimeTypes = jsonCompressionMimeTypes;
    });

    var app = builder.Build();

    app.UseForwardedHeaders();
    app.UseExceptionHandler();

    // First in the pipeline so the headers land on every response — static assets, the
    // WASM payload and API JSON alike, not just the routes that reach an endpoint.
    app.UseSecurityHeaders();

    // The commit this build came from (SDK-stamped as "<version>+<sha>"), so a deploy can prove
    // which build is answering: CI checks /health/live for X-Commit equal to the pushed sha.
    var commit = PoPlatform.Commit;
    app.Use((ctx, next) =>
    {
        ctx.Response.Headers["X-Commit"] = commit;
        return next();
    });

    // A browser that mistypes a URL, or follows a link to an app that was renamed, must get
    // the app: the shell, the header, the skip link and a way back. It used to get
    // `{"status":404,"path":"…","message":"Route not found."}` on a blank white page, because
    // a single `MapFallback` swallowed every unmatched path — which also made the
    // `<NotFound>` block in Routes.razor dead code, since a real navigation never reached the
    // router.
    //
    // A RE-EXECUTING STATUS PAGE, not a catch-all route, and the difference is the status
    // code. A catch-all route matches by definition, so the response says 200 — a soft 404
    // that tells a link checker, a monitor or a search engine the page exists. Setting the
    // status from the page's own OnInitialized does not work either: by then Blazor has begun
    // writing the response. Both versions of that mistake were tried and both shipped a 200
    // (caught by NotFoundRouteRegressionTests and by ProductionBootTests, which saw
    // /openapi/v1.json answer 200 in Production). This middleware re-executes the pipeline
    // against /not-found and then RESTORES the original status, which is the only combination
    // that gives a real 404 with a real body.
    //
    // Anything that already wrote a 4xx body — an unknown /api path, which answers JSON — has
    // started its response, so the middleware leaves it alone. Known routes are untouched.
    app.UseStatusCodePagesWithReExecute("/not-found", "?statusCode={0}");

    // HSTS in Production only: it pins the browser to HTTPS for the max-age, which is
    // exactly wrong to send from a plain-HTTP localhost run.
    if (app.Environment.IsProduction())
        app.UseHsts();

    // ─── Startup configuration health-checks (non-fatal, informational) ──────
    var startupLog = app.Services.GetRequiredService<ILogger<Program>>();
    if (string.IsNullOrWhiteSpace(builder.Configuration["AzureTableStorage:ConnectionString"]) &&
        string.IsNullOrWhiteSpace(builder.Configuration["AzureTableStorage:Endpoint"]))
        startupLog.LogWarning("AzureTableStorage is not configured — report will use local JSON fallback only.");
    if (string.IsNullOrWhiteSpace(aiConnectionString))
        startupLog.LogInformation("ApplicationInsights:ConnectionString is not set — metrics/logs SDK clients will be skipped. Expected in local dev.");

    app.UseSerilogRequestLogging(o =>
    {
        o.EnrichDiagnosticContext = (diag, ctx) =>
        {
            diag.Set("UserId", ctx.User.Identity?.Name ?? "anonymous");
            diag.Set("SessionId", ctx.TraceIdentifier);
            diag.Set("Environment", app.Environment.EnvironmentName);
        };
        o.GetLevel = (ctx, _, ex) =>
        {
            // Ignore expected client disconnect noise (499 / aborted requests).
            if (ctx.Response.StatusCode == 499)
                return LogEventLevel.Debug;
            if (ex is OperationCanceledException && ctx.RequestAborted.IsCancellationRequested)
                return LogEventLevel.Debug;

            // GlobalExceptionHandler already logs the Error with the full exception; a second
            // Error event here for the same request doubles log volume and muddies triage.
            // Warning keeps failed requests visible in the request log without duplication.
            if (ex is not null || ctx.Response.StatusCode >= 500)
                return LogEventLevel.Warning;
            return LogEventLevel.Information;
        };
    });

    // Convert expected client-aborted request cancellations into a 499 response
    // so they do not surface as unhandled exception telemetry.
    app.Use(async (ctx, next) =>
    {
        try
        {
            await next();
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            if (!ctx.Response.HasStarted)
                ctx.Response.StatusCode = 499;
        }
    });

    // Immutable long-term cache for self-hosted fonts and vendored UNITE runtimes; app assets
    // fall through to MapStaticAssets() for precompressed .br serving.
    app.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = ctx =>
        {
            var p = ctx.Context.Request.Path.Value ?? "";
            if (p.StartsWith("/fonts/", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/lib/unite/", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/_content/Radzen.Blazor/", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
        },
    });
    // Run UseResponseCompression AFTER UseStaticFiles so the fingerprinted asset
    // pipeline (MapStaticAssets, .br / .gz) is not double-compressed. JSON-only policy
    // above is the second guard rail; ordering is the first.
    app.UseResponseCompression();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseAntiforgery();
    app.UseRateLimiter();

    // MapStaticAssets serves compressed + fingerprinted static web assets from the client WASM project.
    // Must be called before MapRazorComponents per framework requirement.
    app.MapStaticAssets();

    app.MapRazorComponents<PoPunkouterSoftware.Api.App>()
       .AddInteractiveWebAssemblyRenderMode()
       .AddAdditionalAssemblies(typeof(PoPunkouterSoftware.Client.MainLayout).Assembly);

    // ─── OpenAPI / Scalar UI — never in Production ────────────────────
    // These were mapped unconditionally, so /openapi/v1.json and /scalar/v1 published the
    // full route table, parameter shapes and response schemas of an app with no login to
    // anonymous callers on the live site — including the management routes, which are the
    // ones worth finding. There is no consumer for them in Production: the API has exactly
    // one client and it is compiled from the same solution.
    if (!app.Environment.IsProduction())
    {
        app.MapOpenApi();
        app.MapScalarApiReference(o =>
        {
            o.Title = "PoPunkouterSoftware API";
            o.Theme = ScalarTheme.Default;
        });
    }

    // ─── Host-level plumbing (not part of any slice) ──────────────────
    app.MapGet("/favicon.ico", () => Results.Redirect("/images/favicon.ico", permanent: false))
        .ExcludeFromDescription();
    app.MapGet("/robots.txt", () => Results.Text("User-agent: *\nDisallow:\n", "text/plain"))
        .ExcludeFromDescription();
    app.MapGet("/robots{suffix}.txt", (string suffix) => Results.NoContent())
        .ExcludeFromDescription();

    // ─── Feature slices ───────────────────────────────────────────────
    app.MapConfigEndpoints();
    app.MapAuthEndpoints();
    app.MapHealthEndpoints();
    // Liveness probe (see PoPlatform): the deploy checks its X-Commit header, and this app's
    // own pinger polls the same path on every Po app for the uptime grid.
    app.MapPoLiveness();
    app.MapDiagEndpoints();
    app.MapPortfolioEndpoints();
    app.MapSignInEndpoints();
    app.MapGlobalEndpoints();
    app.MapGlobalUniteGalleryEndpoints();
    app.MapPlaygroundEndpoints();
    app.MapGlobalBehaviourEndpoints();
    app.MapGlobalHistoryEndpoints();
    app.MapGlobalFactoryEndpoints();
    app.MapGlobalBenchmarkEndpoints();
    app.MapModelImportEndpoints();
    app.MapDeployedPackagesEndpoints();
    app.MapVisitEndpoints();
    app.MapHub<RefreshHub>("/hubs/refresh").RequireAuthorization();

    // Legacy top-level UNITE aliases -> canonical routes.
    app.MapGet("/global", (HttpContext ctx) =>
            Results.Redirect($"/global/home{ctx.Request.QueryString}", permanent: false))
        .RequireAuthorization()
        .ExcludeFromDescription();
    app.MapGet("/global/brains", () =>
        Results.Redirect("/global/home", permanent: false))
        .RequireAuthorization()
        .ExcludeFromDescription();
    app.MapGet("/global/contract", () =>
        Results.Redirect("/global/home", permanent: false))
        .RequireAuthorization()
        .ExcludeFromDescription();
    app.MapGet("/global/unite/gallery", () =>
        Results.Redirect("/global/home", permanent: false))
        .RequireAuthorization()
        .ExcludeFromDescription();
    app.MapGet("/global/rl", (string? view) =>
        Results.Redirect(view is "history" or "progress" ? "/global/factory" : "/global/home", permanent: false))
        .RequireAuthorization()
        .ExcludeFromDescription();
    app.MapGet("/global/history", () =>
        Results.Redirect("/global/factory", permanent: false))
        .RequireAuthorization()
        .ExcludeFromDescription();
    // Fleet health is a section of the home page (owner, 2026-12-16); ?filter= carries over as ?fleet=.
    app.MapGet("/global/fleet", (string? filter) =>
        Results.Redirect(PoPunkouterSoftware.Client.FleetHealthSection.FilterHref(string.IsNullOrWhiteSpace(filter) ? "all" : filter), permanent: false))
        .RequireAuthorization()
        .ExcludeFromDescription();

    // Unmatched API route. Every /api/* path is a JSON contract — the WASM client reads
    // these bodies and UnknownApiRoute_Returns404_WithJsonStatusAndPath pins the shape — so
    // an unknown one keeps answering JSON.
    //
    // This is deliberately NOT a MapFallback any more. A fallback matches EVERY unmatched
    // path, so `/does-not-exist` in a browser got this same JSON blob on a blank white page
    // with no header, no skip link and no way back; it also meant the <NotFound> block in
    // Routes.razor could never run for a real navigation. Everything outside /api now reaches
    // UseStatusCodePagesWithReExecute above, which renders NotFoundPage.razor with the app's own
    // chrome and a real 404; this route answers JSON for anything under /api.
    app.Map("/api/{**rest}", async (HttpContext ctx) =>
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        await ctx.Response.WriteAsJsonAsync(new
        {
            status = 404,
            path = ctx.Request.Path.Value,
            message = "Route not found."
        });
    })
    .ExcludeFromDescription();

    // Read the cloud model list once at start-up, so Step 1 lists them on the first visit.
    _ = app.Services.GetRequiredService<PoPunkouterSoftware.Infrastructure.UniteCloudCreatures>().RefreshAsync(CancellationToken.None);
    _ = app.Services.GetRequiredService<PoPunkouterSoftware.Infrastructure.UniteCloudBrains>().RefreshAsync(CancellationToken.None);

    app.Run();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[STARTUP FATAL ERROR]: {ex}");
    Log.Fatal(ex, "PoPunkouterSoftware terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}


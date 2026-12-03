using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Testcontainers.Azurite;

namespace PoPunkouterSoftware.Integration;

/// <summary>
/// Full in-process host wired to a REAL Azurite table service: the only storage config the
/// host sees is the container's connection string, so the /api/diag read endpoints exercise
/// the genuine Table Storage path (gzip round-trip, history rows, summary rows) end to end.
/// The container starts in InitializeAsync BEFORE any host creation — safe because the
/// WebApplicationFactory host builds lazily on the first CreateClient/Services access.
/// </summary>
public sealed class AzuriteWebApp : WebApplicationFactory<Program>, IAsyncLifetime
{
    // Built only when Docker answers: xunit creates a class fixture even when every test using it is skipped,
    // and building a container needs a Docker endpoint.
    private readonly AzuriteContainer? _azurite = Docker.IsAvailable
        ? new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest").Build()
        : null;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Serilog.Log.Logger = Serilog.Core.Logger.None;

        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Same hermetic-run keys as TestWebAppFixture: both Key Vault keys must be
                // cleared or the real shared vault loads and leaks secrets.
                ["KeyVault:Uri"] = "",
                ["AzureKeyVaultUri"] = "",
                ["ApplicationInsights:ConnectionString"] = "",
                ["Pinger:Enabled"] = "false",
                ["AzureTableStorage:ConnectionString"] = _azurite?.GetConnectionString() ?? "",
            });
        });
    }

    Task IAsyncLifetime.InitializeAsync() => _azurite?.StartAsync() ?? Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync()
    {
        // Tear the host down first so nothing is still talking to storage, then the container.
        await base.DisposeAsync();
        if (_azurite is not null)
            await _azurite.DisposeAsync();
    }
}

public class AzuriteWebAppTests : IClassFixture<AzuriteWebApp>
{
    private readonly AzuriteWebApp _app;

    public AzuriteWebAppTests(AzuriteWebApp app) => _app = app;

    private async Task<AzureReport> SeedReportAsync()
    {
        var report = new AzureReport
        {
            GeneratedAt = DateTime.UtcNow,
            Subscription = new SubscriptionInfo { Name = "Azurite-Seeded-Sub" },
            WebServices = new WebServicesInfo
            {
                Total = 2,
                ByStatus = new ByStatusInfo { Active = 1, Broken = 1 },
                Services = new List<WebService>
                {
                    new()
                    {
                        Name = "app-po-alpha",
                        FriendlyName = "PoAlpha",
                        Url = "https://po-alpha.azurewebsites.net",
                        HttpStatus = ServiceHealth.Active,
                        Connectivity = new ConnectivityInfo { Success = true, ResponseTime = 42 },
                    },
                    new()
                    {
                        Name = "app-po-beta",
                        FriendlyName = "PoBeta",
                        Url = "https://po-beta.azurewebsites.net",
                        HttpStatus = ServiceHealth.Broken,
                        Connectivity = new ConnectivityInfo { Success = false, Error = "503" },
                    },
                },
            },
        };

        // AzureReportStore is a singleton in Program.cs — the endpoints read the same instance.
        var store = _app.Services.GetRequiredService<AzureReportStore>();
        var saved = await store.SaveAsync(report);
        saved.IsSuccess.Should().BeTrue(because: "seeding through the real store must succeed against Azurite");
        return report;
    }

    [DockerFact]
    public async Task AzuriteWebAppTests_Group01()
    {
        await Step.RunAsync("SeededReport_IsServedBy_DiagReportEndpoint", () => SeededReport_IsServedBy_DiagReportEndpoint());
        await Step.RunAsync("DiagSummary_Returns200_WithComputedHealthPercent", () => DiagSummary_Returns200_WithComputedHealthPercent());
        await Step.RunAsync("Behaviours_SeedAddEditAndRefuse_AgainstRealTables", () => Behaviours_SeedAddEditAndRefuse_AgainstRealTables());
        await Step.RunAsync("Behaviours_TrainPreviewContinueAndOneRunAtATime_AgainstRealTables", () => Behaviours_TrainPreviewContinueAndOneRunAtATime_AgainstRealTables());
        await Step.RunAsync("ModelImport_OffThePc_SaysWhyAndRefusesTheUpload", () => ModelImport_OffThePc_SaysWhyAndRefusesTheUpload());
    }

    // Step 1 · Add a model: the test host is not the owner's PC (Testing, not Development), so the importer is not
    // available; the status says why and an upload is refused with that reason (409), never half-run.
    private async Task ModelImport_OffThePc_SaysWhyAndRefusesTheUpload()
    {
        var client = _app.CreateSignedInClient();
        client.DefaultRequestHeaders.Add("X-Management-Request", "1");
        var status = await client.GetFromJsonAsync("/api/global/models/import", GlobalJsonContext.Default.ModelImportStatusDto);
        status!.Available.Should().BeFalse();
        status.Reason.Should().Contain("PC");
        status.Jobs.Should().BeEmpty();

        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent([0x67, 0x6C, 0x54, 0x46]);
        form.Add(file, ModelImportFields.File, "kim.glb");
        form.Add(new StringContent("kim"), ModelImportFields.Id);
        using var resp = await client.PostAsync("/api/global/models/import", form);
        resp.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("PC");
    }

    // Slice 3 against a real table. The test host has no GCP credentials and is not the laptop, so only previews run:
    // a dry run records nothing, Continue resumes a recorded stopped session's checkpoint, laptop training is refused
    // off the laptop, and a running session blocks a second start (its probe cannot answer, so it stays running).
    private async Task Behaviours_TrainPreviewContinueAndOneRunAtATime_AgainstRealTables()
    {
        var client = _app.CreateSignedInClient();
        client.DefaultRequestHeaders.Add("X-Management-Request", "1");
        (await client.GetAsync("/api/global/behaviours")).EnsureSuccessStatusCode(); // seeds the table

        var detail = await client.GetFromJsonAsync("/api/global/behaviours/r1_walk", GlobalJsonContext.Default.UniteBehaviourDetailDto);
        detail!.Sessions.Should().BeEmpty();
        detail.LaptopAvailable.Should().BeFalse();
        detail.CloudMode.Should().Be("unconfigured");
        detail.StartProblem.Should().BeNull();

        var dry = await PostTrainAsync(client, "r1_walk", new BehaviourTrainRequest { Target = TrainingTargets.Cloud, Hours = 2, Dry = true });
        dry.Ok.Should().BeTrue();
        dry.Output.Should().Contain("DRY RUN").And.Contain("unite_train.py").And.Contain("--skill walk").And.NotContain("--continue-from");

        var store = _app.Services.GetRequiredService<UniteBehaviourStore>();
        var t0 = DateTimeOffset.UtcNow.AddHours(-2);
        const string checkpoint = "gs://po-rl-training-7106-jobs/jobs/r1_walk_old/docs/unite/cloud_runs/r1_walk_old/checkpoint.pt";
        (await store.SaveSessionAsync(new UniteBehaviourSession
        {
            BehaviourId = "r1_walk",
            RunId = "r1_walk_old",
            Target = TrainingTargets.Cloud,
            State = SessionStates.Stopped,
            StartedAt = t0,
            EndedAt = t0.AddHours(1),
            Checkpoint = checkpoint,
            HasCheckpoint = true,
        })).Should().Be(UniteBehaviourWrite.Ok);

        detail = await client.GetFromJsonAsync("/api/global/behaviours/r1_walk", GlobalJsonContext.Default.UniteBehaviourDetailDto);
        detail!.ContinueRunId.Should().Be("r1_walk_old");
        var resumed = await PostTrainAsync(client, "r1_walk", new BehaviourTrainRequest { Target = TrainingTargets.Cloud, Continue = true, Dry = true });
        resumed.Output.Should().Contain("gcloud storage cp --quiet").And.Contain(checkpoint).And.Contain("--continue-from");

        var laptop = await PostTrainAsync(client, "r1_walk", new BehaviourTrainRequest { Target = TrainingTargets.Laptop });
        laptop.Ok.Should().BeFalse();
        laptop.Output.Should().Contain("only when this app runs on the laptop");

        // Watch (slice 5): only a recorded candidate's .onnx / sidecar is served, and nothing else from the run.
        var unknown = new string('a', 64);
        (await client.GetAsync($"/api/global/behaviours/r1_walk/candidates/{unknown}/onnx")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/global/behaviours/r1_walk/candidates/{unknown}/latest.pt")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/global/behaviours/r1_walk/candidates/..%2F..%2Fsecrets/onnx")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Mark Complete and Improve (slice 6): no result meets the contract here, nothing is Complete, and the test host is
        // not the PC, so both are refused with the reason; the behaviour is left as it was.
        var complete = await client.PostAsJsonAsync("/api/global/behaviours/r1_walk/complete",
            new BehaviourCompleteRequest { PolicySha256 = unknown }, GlobalJsonContext.Default.BehaviourCompleteRequest);
        complete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await complete.Content.ReadAsStringAsync()).Should().Contain("no training result yet");
        var improve = await client.PostAsJsonAsync("/api/global/behaviours/r1_walk/improve",
            new BehaviourImproveRequest { Requirements = "Faster." }, GlobalJsonContext.Default.BehaviourImproveRequest);
        improve.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await improve.Content.ReadAsStringAsync()).Should().Contain("Only a Complete behaviour");

        var noRun = await client.PostAsync("/api/global/behaviours/r1_walk/stop", JsonContent.Create(new { }));
        noRun.StatusCode.Should().Be(HttpStatusCode.Conflict);

        await store.SaveSessionAsync(new UniteBehaviourSession
        {
            BehaviourId = "r1_walk",
            RunId = "r1_walk_now",
            Target = TrainingTargets.Cloud,
            StartedAt = t0.AddHours(1.5),
            Checkpoint = checkpoint.Replace("r1_walk_old", "r1_walk_now", StringComparison.Ordinal),
        });
        detail = await client.GetFromJsonAsync("/api/global/behaviours/r1_walk", GlobalJsonContext.Default.UniteBehaviourDetailDto);
        detail!.Sessions.Select(s => s.RunId).Should().Equal("r1_walk_now", "r1_walk_old");
        detail.StartProblem.Should().Contain("already training");
        var second = await client.PostAsJsonAsync("/api/global/behaviours/r1_walk/train",
            new BehaviourTrainRequest { Target = TrainingTargets.Cloud }, GlobalJsonContext.Default.BehaviourTrainRequest);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    private static async Task<TrainActionResponse> PostTrainAsync(HttpClient client, string id, BehaviourTrainRequest request)
    {
        var resp = await client.PostAsJsonAsync($"/api/global/behaviours/{id}/train", request, GlobalJsonContext.Default.BehaviourTrainRequest);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainActionResponse))!;
    }

    // The behaviour workshop against a real table (docs/architecture.md, R1 behaviour workshop): the first read seeds the R1 backlog, an add is
    // Not trained, a taken id is 409, a trained behaviour's skill is locked, and the route id wins over the body.
    private async Task Behaviours_SeedAddEditAndRefuse_AgainstRealTables()
    {
        var client = _app.CreateSignedInClient();
        client.DefaultRequestHeaders.Add("X-Management-Request", "1");

        var first = await client.GetFromJsonAsync("/api/global/behaviours", GlobalJsonContext.Default.UniteBehaviourListDto);
        first!.Saved.Should().BeTrue();
        first.Behaviours.Should().Contain(b => b.Id == "r1_stand" && (b.Status == BehaviourStatuses.NotTrained || b.Status == BehaviourStatuses.InProgress));

        var wave = new UniteBehaviourEditRequest { Id = "r1_wave", Skill = "wave", Title = "Wave", Importance = 4, Requirements = "Wave the right arm." };
        var created = await client.PostAsJsonAsync("/api/global/behaviours", wave, GlobalJsonContext.Default.UniteBehaviourEditRequest);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        (await created.Content.ReadFromJsonAsync(GlobalJsonContext.Default.UniteBehaviourDto))!.Status.Should().Be(BehaviourStatuses.NotTrained);

        (await client.PostAsJsonAsync("/api/global/behaviours", wave, GlobalJsonContext.Default.UniteBehaviourEditRequest))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        // Every UNITE model can be trained, but only a model UNITE knows; the model is fixed once created.
        var kim = new UniteBehaviourEditRequest { Id = "kim_wave", Creature = "kim", Skill = "wave", Title = "Wave", Importance = 4, Requirements = "Wave." };
        var kimCreated = await client.PostAsJsonAsync("/api/global/behaviours", kim, GlobalJsonContext.Default.UniteBehaviourEditRequest);
        kimCreated.StatusCode.Should().Be(HttpStatusCode.Created);
        (await kimCreated.Content.ReadFromJsonAsync(GlobalJsonContext.Default.UniteBehaviourDto))!.Creature.Should().Be("kim");
        kim.Id = "nope_wave";
        kim.Creature = "no_such_robot";
        (await client.PostAsJsonAsync("/api/global/behaviours", kim, GlobalJsonContext.Default.UniteBehaviourEditRequest))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        kim.Creature = "go2";
        (await client.PutAsJsonAsync("/api/global/behaviours/kim_wave", kim, GlobalJsonContext.Default.UniteBehaviourEditRequest))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        wave.Id = "r1_stand"; // ignored: the route names the behaviour
        wave.Requirements = "Wave both arms.";
        var edited = await client.PutAsJsonAsync("/api/global/behaviours/r1_wave", wave, GlobalJsonContext.Default.UniteBehaviourEditRequest);
        edited.StatusCode.Should().Be(HttpStatusCode.OK);
        (await edited.Content.ReadFromJsonAsync(GlobalJsonContext.Default.UniteBehaviourDto))!.Requirements.Should().Be("Wave both arms.");

        var stand = first.Behaviours.Single(b => b.Id == "r1_stand");
        if (stand.Status == BehaviourStatuses.NotTrained)
        {
            var store = _app.Services.GetRequiredService<UniteBehaviourStore>();
            var (_, record, etag) = await store.GetAsync("r1_stand");
            await store.ReplaceAsync(record! with { Status = BehaviourStatuses.InProgress }, etag);
        }

        var reskill = new UniteBehaviourEditRequest { Skill = "balance", Title = stand.Title, Importance = stand.Importance, Requirements = stand.Requirements };
        var locked = await client.PutAsJsonAsync("/api/global/behaviours/r1_stand", reskill, GlobalJsonContext.Default.UniteBehaviourEditRequest);
        locked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await locked.Content.ReadAsStringAsync()).Should().Contain("skill can change only before training");

        (await client.PutAsJsonAsync("/api/global/behaviours/r1_nope", reskill, GlobalJsonContext.Default.UniteBehaviourEditRequest))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var after = await client.GetFromJsonAsync("/api/global/behaviours", GlobalJsonContext.Default.UniteBehaviourListDto);
        after!.Behaviours.Should().Contain(b => b.Id == "r1_wave" && b.Requirements == "Wave both arms.");
        after.Behaviours.Single(b => b.Id == "r1_stand").Skill.Should().Be("stand");
    }

    private async Task SeededReport_IsServedBy_DiagReportEndpoint()
    {
        await SeedReportAsync();
        var client = _app.CreateSignedInClient();

        var resp = await client.GetAsync("/api/diag/report");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("subscription").GetProperty("name").GetString()
            .Should().Be("Azurite-Seeded-Sub");
        doc.RootElement.GetProperty("webServices").GetProperty("total").GetInt32().Should().Be(2);
    }

    private async Task DiagSummary_Returns200_WithComputedHealthPercent()
    {
        await SeedReportAsync();
        var client = _app.CreateSignedInClient();

        var resp = await client.GetAsync("/api/diag/summary");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var healthPercent = doc.RootElement.GetProperty("healthPercent").GetInt32();
        healthPercent.Should().Be(50, because: "the seeded report has 1 active of 2 total services");
        doc.RootElement.GetProperty("subscriptionName").GetString().Should().Be("Azurite-Seeded-Sub");
    }
}


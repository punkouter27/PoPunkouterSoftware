using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PoPunkouterSoftware.Api;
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
                ["UniteBehaviours:AllowEmulatorForTests"] = "true",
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
        await Step.RunAsync("TrainingRuns_RegisterFromTheCommandLine_AgainstRealTables", () => TrainingRuns_RegisterFromTheCommandLine_AgainstRealTables());
        await Step.RunAsync("TrainingRuns_AdoptRunFoldersOnce_AgainstRealTables", () => TrainingRuns_AdoptRunFoldersOnce_AgainstRealTables());
    }

    // One record of training: a run started from the command line (unite_pipeline.py, gcp_queue.py) records itself on the
    // behaviour with its creature and skill, moves with the run, is listed on Step 4, and never lands on the wrong behaviour.
    private async Task TrainingRuns_RegisterFromTheCommandLine_AgainstRealTables()
    {
        var store = _app.Services.GetRequiredService<UniteBehaviourStore>();
        var client = _app.CreateSignedInClient();
        client.DefaultRequestHeaders.Add("X-Management-Request", "1");
        (await client.GetAsync("/api/global/behaviours")).EnsureSuccessStatusCode(); // seeds the table
        async Task<HttpResponseMessage> Register(TrainingRunRegisterRequest r) =>
            await client.PostAsJsonAsync("/api/global/training/runs", r, GlobalJsonContext.Default.TrainingRunRegisterRequest);
        var run = new TrainingRunRegisterRequest
        {
            RunId = "r1_stand_cli",
            Target = TrainingTargets.Laptop,
            Creature = "unitree_r1_a5",
            Skill = "stand",
            Source = "unite_pipeline.py",
            Iterations = 500,
        };

        var first = await Register(run);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        (await first.Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainingRunAdoptResultDto))!.Adopted.Should().ContainSingle()
            .Which.Should().StartWith("r1_stand_cli -> r1_stand ");
        (await (await Register(run)).Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainingRunAdoptResultDto))!.Known
            .Should().ContainSingle("a chunk that changes nothing writes nothing");

        var progress = await client.GetFromJsonAsync("/api/global/training/progress", GlobalJsonContext.Default.BehaviourProgressDto);
        progress!.Runs.Should().Contain(r => r.RunId == "r1_stand_cli" && r.BehaviourId == "r1_stand" && r.State == SessionStates.Running
            && r.Iterations == 500, "the run's own --iters, not the 3910-iteration default");
        run.Iterations = 300; // the pipeline's next chunk
        (await (await Register(run)).Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainingRunAdoptResultDto))!.Adopted.Should().ContainSingle();
        (await store.ListSessionsAsync("r1_stand"))!.Single(s => s.RunId == "r1_stand_cli").PlannedIterations.Should().Be(300);

        run.State = SessionStates.Finished;
        (await Register(run)).StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await client.GetFromJsonAsync("/api/global/behaviours/r1_stand", GlobalJsonContext.Default.UniteBehaviourDetailDto);
        detail!.Sessions.Should().ContainSingle(s => s.RunId == "r1_stand_cli").Which.State.Should().Be(SessionStates.Finished);
        detail.Behaviour.Status.Should().NotBe(BehaviourStatuses.NotTrained, "a behaviour that trains is In progress, as when Step 3 starts it");
        (await client.GetFromJsonAsync("/api/global/training/progress", GlobalJsonContext.Default.BehaviourProgressDto))!.Runs
            .Single(r => r.RunId == "r1_stand_cli").Percent.Should().Be(100, "a finished run never shows under 100%");

        // A cloud job's run folder is where its --out put it (one folder down for catalog jobs).
        (await Register(new TrainingRunRegisterRequest
        {
            RunId = "r1_walk_cloud_cli",
            Target = TrainingTargets.Cloud,
            Creature = "unitree_r1_a5",
            Skill = "walk",
            Subfolder = "walk",
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await store.ListSessionsAsync("r1_walk"))!.Single(s => s.RunId == "r1_walk_cloud_cli").Checkpoint
            .Should().EndWith("/jobs/r1_walk_cloud_cli/docs/unite/cloud_runs/r1_walk_cloud_cli/walk/checkpoint.pt");

        var orphan = await Register(new TrainingRunRegisterRequest { RunId = "worm_cli", Creature = "worm", Skill = "crawl" });
        orphan.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await orphan.Content.ReadAsStringAsync()).Should().Contain("no behaviour trains worm");
        (await Register(new TrainingRunRegisterRequest { RunId = "../x", Creature = "worm", Skill = "crawl" })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);

        var noHeader = _app.CreateSignedInClient();
        (await noHeader.PostAsJsonAsync("/api/global/training/runs", run, GlobalJsonContext.Default.TrainingRunRegisterRequest)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden, "a cross-site form cannot record runs");
    }

    private sealed class PcEnvironment(string root) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    // Adopt: the runs on the PC that never registered (trained before, or with the site down) get sessions, once. A laptop
    // pipeline still training stays Running although its last chunk wrote a card; a cloud job's pulled result is read one
    // folder down; worm (no behaviour) and a legacy brain are left out with the reason.
    private async Task TrainingRuns_AdoptRunFoldersOnce_AgainstRealTables()
    {
        var root = Path.Combine(Path.GetTempPath(), $"po-adopt-test-{Guid.NewGuid():N}");
        void Write(string rel, string text) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, rel))!); File.WriteAllText(Path.Combine(root, rel), text); }
        const string walkSidecar = """{"creature":"unitree_r1_a5","skill":"walk","contract_version":3,"policy_sha256":"x"}""";
        try
        {
            Write("PoPunkouterSoftware.slnx", "");
            Write("docs/unite/tools/unite_train.py", "");
            Write("docs/unite/behaviour_runs/r1_walk_done/policy.json", walkSidecar);
            Write("docs/unite/behaviour_runs/r1_walk_done/policy.training.json", "{}");
            Write("docs/unite/behaviour_runs/r1_walk_done/train_log.csv", "iter,env_steps\n1,100\n");
            Write("docs/unite/behaviour_runs/r1_stand_live/policy.json", walkSidecar.Replace("walk", "stand", StringComparison.Ordinal));
            Write("docs/unite/behaviour_runs/r1_stand_live/policy.training.json", "{}");
            Write("docs/unite/behaviour_runs/r1_stand_live/train_log.csv", "iter,env_steps\n1,100\n");
            Write("scripts/global/.local/unite_pipeline/r1_stand_live/status.json",
                """{"creature":"unitree_r1_a5","skill":"stand","state":"training","started":"2026-12-03T17:42:51+00:00"}""");
            Write("docs/unite/behaviour_runs/worm_done/policy.json", """{"creature":"worm","skill":"crawl","contract_version":3}""");
            Write("docs/unite/behaviour_runs/legacy_done/policy.json", """{"creature":"unitree_r1_a5","skill":"walk"}""");
            Write("scripts/gcp/runs/r1_walk_cloud_done/job.env",
                "RUN_ID='r1_walk_cloud_done'\nCOMMAND='.venv/bin/python -u unite_train.py --creature unitree_r1_a5 --skill walk --out ../cloud_runs/r1_walk_cloud_done/walk'\n");
            const string pulled = "scripts/gcp/runs/r1_walk_cloud_done/artifacts/docs/unite/cloud_runs/r1_walk_cloud_done/walk";
            Write($"{pulled}/policy.json", walkSidecar);
            Write($"{pulled}/policy.training.json", "{}");
            Write($"{pulled}/train_log.csv", "iter,env_steps\n1,100\n");
            // Step 3's own laptop run, recorded at the adoption time by an older adopt: moved to its launch.txt time.
            Write("docs/unite/behaviour_runs/r1_walk_late/launch.txt", "uv run python -u unite_train.py --creature unitree_r1_a5 --skill walk --iters 102 --out x");
            Write("docs/unite/behaviour_runs/r1_walk_late/train_log.csv", "iter,env_steps,wall_s\n1,100,10\n");
            var launched = new DateTime(2026, 12, 3, 19, 43, 34, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(root, "docs/unite/behaviour_runs/r1_walk_late/launch.txt"), launched);
            var jobEnvAt = new DateTime(2026, 12, 3, 17, 43, 54, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(root, "scripts/gcp/runs/r1_walk_cloud_done/job.env"), jobEnvAt);

            var env = new PcEnvironment(root);
            var data = _app.Services.GetRequiredService<GlobalDataStore>();
            var local = new LocalTrainingService(env, data, NullLogger<LocalTrainingService>.Instance);
            var laptop = new BehaviourLaptopTrainer(env, local, TimeProvider.System, NullLogger<BehaviourLaptopTrainer>.Instance);
            var cloud = new GcpTrainingService(_app.Services.GetRequiredService<IHttpClientFactory>(), new ConfigurationBuilder().Build(),
                env, data, NullLogger<GcpTrainingService>.Instance);
            var store = _app.Services.GetRequiredService<UniteBehaviourStore>();
            var registry = new TrainingRunRegistry(store, laptop, cloud, env, TimeProvider.System, NullLogger<TrainingRunRegistry>.Instance);
            var adoptedAt = DateTimeOffset.UtcNow;
            (await store.SaveSessionAsync(new UniteBehaviourSession
            {
                BehaviourId = "r1_walk",
                RunId = "r1_walk_late",
                Target = TrainingTargets.Laptop,
                State = SessionStates.Finished,
                StartedAt = adoptedAt,
                Checkpoint = "docs/unite/behaviour_runs/r1_walk_late/checkpoint.pt",
            })).Should().Be(UniteBehaviourWrite.Ok);

            var adopted = (await registry.AdoptAsync(CancellationToken.None))!;
            adopted.Adopted.Should().BeEquivalentTo(
                "r1_stand_live -> r1_stand (Laptop, running)",
                "r1_walk_done -> r1_walk (Laptop, finished)",
                "r1_walk_cloud_done -> r1_walk (Google Cloud, finished)");
            adopted.Skipped.Should().Contain(s => s.StartsWith("worm_done: no behaviour trains worm", StringComparison.Ordinal))
                .And.Contain(s => s.StartsWith("legacy_done: its brain is not a UNITE brain", StringComparison.Ordinal));

            var again = (await registry.AdoptAsync(CancellationToken.None))!;
            again.Adopted.Should().BeEmpty("adopting is idempotent");
            again.Known.Should().Contain(["r1_stand_live", "r1_walk_done", "r1_walk_cloud_done", "r1_walk_late"], "the second adopt corrects nothing");
            adopted.Known.Should().ContainSingle(k => k.StartsWith("r1_walk_late (corrected: started 2026-12-03 19:43 UTC", StringComparison.Ordinal));

            var walk = (await store.ListSessionsAsync("r1_walk"))!;
            walk.Single(s => s.RunId == "r1_walk_cloud_done").Checkpoint.Should().EndWith("/r1_walk_cloud_done/walk/checkpoint.pt");
            walk.Single(s => s.RunId == "r1_walk_cloud_done").StartedAt.Should().Be(new DateTimeOffset(jobEnvAt), "launched when gcp_queue.py wrote job.env");
            var late = walk.Should().ContainSingle(s => s.RunId == "r1_walk_late", "the move leaves no duplicate row").Which;
            (late.StartedAt, late.PlannedIterations).Should().Be((new DateTimeOffset(launched), 102));
            walk.Single(s => s.RunId == "r1_walk_done").EndedAt.Should().BeCloseTo(
                new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(root, "docs/unite/behaviour_runs/r1_walk_done/policy.training.json")), TimeSpan.Zero),
                TimeSpan.FromSeconds(1), "a run found later keeps its real end time");
            (await store.ListSessionsAsync("r1_stand"))!.Single(s => s.RunId == "r1_stand_live").StartedAt
                .Should().Be(new DateTimeOffset(2026, 12, 3, 17, 42, 51, TimeSpan.Zero));

            // Steps 4 and 5 read each run where it is: the laptop folder, and the pulled cloud result one folder down.
            laptop.ReadRunFile("r1_walk_done", "train_log.csv").Should().StartWith("iter");
            (await cloud.ReadRunFileAsync("r1_walk_cloud_done", "policy.json", CancellationToken.None)).Should().Be(walkSidecar);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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

        // A simple creature made from code (no file) is refused the same way off the PC, and a size the generator
        // cannot build is turned away by validation before anything runs.
        using var made = await client.PostAsJsonAsync("/api/global/models/primitive",
            new ModelPrimitiveRequest { Id = "worm3", Segments = 3 }, GlobalJsonContext.Default.ModelPrimitiveRequest);
        made.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        (await made.Content.ReadAsStringAsync()).Should().Contain("PC");
        using var tooLong = await client.PostAsJsonAsync("/api/global/models/primitive",
            new ModelPrimitiveRequest { Id = "worm9", Segments = ModelPrimitives.MaxSegments + 1 }, GlobalJsonContext.Default.ModelPrimitiveRequest);
        tooLong.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await tooLong.Content.ReadAsStringAsync()).Should().Contain("segments");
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

        // Step 3 starts from the best brain it can (owner, 2026-12-03): r1_walk has none, so the R1 stand's finished cloud
        // brain is fine-tuned on the full envelope; "from scratch" opts out.
        const string standRun = "r1_stand_seed";
        await store.SaveSessionAsync(new UniteBehaviourSession
        {
            BehaviourId = "r1_stand",
            RunId = standRun,
            Target = TrainingTargets.Cloud,
            State = SessionStates.Finished,
            StartedAt = t0.AddMinutes(5),
            EndedAt = t0.AddMinutes(50),
            Checkpoint = $"gs://po-rl-training-7106-jobs/jobs/{standRun}/docs/unite/cloud_runs/{standRun}/stand/checkpoint.pt",
            HasCheckpoint = true,
        });
        await store.SaveCandidateAsync("r1_stand", new BehaviourCandidateDto
        {
            PolicySha256 = new string('b', 64),
            RunId = standRun,
            Target = TrainingTargets.Cloud,
            ProducedAt = t0.AddMinutes(50),
            Corners = Enumerable.Range(0, 10).ToDictionary(i => $"c{i}", i => i < 9),
            ContractMajor = 3,
            CurrentContractMajor = 3,
        });
        detail = await client.GetFromJsonAsync("/api/global/behaviours/r1_walk", GlobalJsonContext.Default.UniteBehaviourDetailDto);
        detail!.StartFrom.Should().ContainSingle().Which.Should().BeEquivalentTo(new BehaviourSeedDto
        {
            Target = TrainingTargets.Cloud,
            Kind = "model",
            RunId = standRun,
            BehaviourTitle = detail.StartFrom[0].BehaviourTitle,
            Skill = "stand",
            Creature = "unitree_r1_a5",
            CornersHeld = 9,
            Corners = 10,
            Checkpoint = $"gs://po-rl-training-7106-jobs/jobs/{standRun}/docs/unite/cloud_runs/{standRun}/stand/latest.pt",
        });
        var seeded = await PostTrainAsync(client, "r1_walk", new BehaviourTrainRequest { Target = TrainingTargets.Cloud, Dry = true });
        seeded.Output.Should().StartWith($"Starts from {standRun}").And.Contain($"{standRun}/stand/latest.pt")
            .And.Contain("--resume-from").And.Contain("--curriculum full").And.Contain($"{TrainingSchedule.Iterations} iterations");
        var scratch = await PostTrainAsync(client, "r1_walk", new BehaviourTrainRequest { Target = TrainingTargets.Cloud, Dry = true, Scratch = true });
        scratch.Output.Should().StartWith("Starts from scratch").And.NotContain("--resume-from").And.NotContain("--curriculum full");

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
        // The seed is In progress when the crawl's brains.json already has a walk brain, else Not trained: refused either way.
        (await complete.Content.ReadAsStringAsync()).Should().ContainAny("no training result yet", "not one of this behaviour's finished runs");
        var improve = await client.PostAsJsonAsync("/api/global/behaviours/r1_walk/improve",
            new BehaviourImproveRequest { Requirements = "Faster." }, GlobalJsonContext.Default.BehaviourImproveRequest);
        improve.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await improve.Content.ReadAsStringAsync()).Should().Contain("Only a Complete behaviour");

        var noRun = await client.PostAsync("/api/global/behaviours/r1_walk/stop", JsonContent.Create(new { }));
        noRun.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // Remove (2026-12-05): a behaviour that was never trained is deleted, so its id is free again; one with a run is
        // retired (kept in the table, off the list); an unknown id is 404.
        var typo = new UniteBehaviourRecord { Id = "r1_typo", Title = "Typo", Creature = UniteBehaviourCatalog.R1, Skill = "stand", Status = BehaviourStatuses.NotTrained, UpdatedAt = t0 };
        (await store.AddAsync(typo)).Should().Be(UniteBehaviourWrite.Ok);
        (await client.DeleteAsync("/api/global/behaviours/r1_typo")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await store.GetAsync("r1_typo")).Outcome.Should().Be(UniteBehaviourWrite.Missing);
        (await store.AddAsync(typo)).Should().Be(UniteBehaviourWrite.Ok, "the id is free again");
        (await store.SaveSessionAsync(new UniteBehaviourSession
        {
            BehaviourId = "r1_typo",
            RunId = "r1_typo_run",
            Target = TrainingTargets.Cloud,
            Checkpoint = checkpoint.Replace("r1_walk_old", "r1_typo_run", StringComparison.Ordinal),
            State = SessionStates.Stopped,
            StartedAt = t0,
            EndedAt = t0.AddMinutes(5),
        })).Should().Be(UniteBehaviourWrite.Ok);
        (await client.DeleteAsync("/api/global/behaviours/r1_typo")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await store.GetAsync("r1_typo")).Record!.Retired.Should().BeTrue("its run is kept");
        (await client.GetFromJsonAsync("/api/global/behaviours", GlobalJsonContext.Default.UniteBehaviourListDto))!
            .Behaviours.Should().NotContain(b => b.Id == "r1_typo");
        (await client.DeleteAsync("/api/global/behaviours/r1_typo")).StatusCode.Should().Be(HttpStatusCode.Conflict, "already removed");
        (await client.DeleteAsync("/api/global/behaviours/r1_nothing")).StatusCode.Should().Be(HttpStatusCode.NotFound);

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

        // A behaviour can name its model, but only a model UNITE knows; the model is fixed once created.
        var named = new UniteBehaviourEditRequest { Id = "r1_wave_named", Creature = "unitree_r1_a5", Skill = "wave", Title = "Wave", Importance = 4, Requirements = "Wave." };
        var namedCreated = await client.PostAsJsonAsync("/api/global/behaviours", named, GlobalJsonContext.Default.UniteBehaviourEditRequest);
        namedCreated.StatusCode.Should().Be(HttpStatusCode.Created);
        (await namedCreated.Content.ReadFromJsonAsync(GlobalJsonContext.Default.UniteBehaviourDto))!.Creature.Should().Be("unitree_r1_a5");
        named.Id = "nope_wave";
        named.Creature = "no_such_robot";
        (await client.PostAsJsonAsync("/api/global/behaviours", named, GlobalJsonContext.Default.UniteBehaviourEditRequest))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PutAsJsonAsync("/api/global/behaviours/r1_wave_named", named, GlobalJsonContext.Default.UniteBehaviourEditRequest))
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


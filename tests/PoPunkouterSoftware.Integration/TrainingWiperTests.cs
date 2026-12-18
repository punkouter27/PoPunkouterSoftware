using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PoPunkouterSoftware.Api;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Integration;

/// <summary>
/// Model deletion end-to-end (without touching the real repo or Azure): verifies stopping in-progress runs,
/// deleting all behaviors (complete + in-progress + not-trained) and orphaned AI skills, removing all local
/// files/factory traces, and keeping protected R1 and unrelated models intact.
/// </summary>
public sealed class TrainingWiperTests
{
    [Fact]
    public async Task DeleteModel_StopsInProgressTraining_DeletesAllBehaviorsAndTraces_AndProtectsR1()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), "unite-wiper-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRepo);
            File.WriteAllText(Path.Combine(tempRepo, "PoPunkouterSoftware.slnx"), "");

            // Minimal trainer & remove_model.py so LocalTrainingService + BehaviourLaptopTrainer + TrainingWiper are active.
            var toolsDir = Path.Combine(tempRepo, "unite", "tools");
            Directory.CreateDirectory(toolsDir);
            File.WriteAllText(Path.Combine(toolsDir, "unite_train.py"), "# stub\n");

            var scriptsGlobal = Path.Combine(tempRepo, "scripts", "global");
            Directory.CreateDirectory(scriptsGlobal);
            File.Copy(RepoPaths.At("scripts", "global", "remove_model.py"), Path.Combine(scriptsGlobal, "remove_model.py"));

            // Models & App_Data snapshots
            var creaturesDir = Path.Combine(tempRepo, "unite", "creatures");
            Directory.CreateDirectory(Path.Combine(creaturesDir, "demo_bot"));
            Directory.CreateDirectory(Path.Combine(creaturesDir, "other_bot"));
            File.WriteAllText(Path.Combine(creaturesDir, "demo_bot", "contract.json"), """{"kind":"humanoid"}""");
            File.WriteAllText(Path.Combine(creaturesDir, "other_bot", "contract.json"), """{"kind":"humanoid"}""");

            var appDataDir = Path.Combine(tempRepo, "src", "PoPunkouterSoftware.Api", "App_Data", "global");
            var galleryDir = Path.Combine(appDataDir, "unite_gallery");
            Directory.CreateDirectory(Path.Combine(galleryDir, "runtime"));
            Directory.CreateDirectory(Path.Combine(galleryDir, "demo_bot"));
            File.WriteAllText(Path.Combine(galleryDir, "demo_bot.gif"), "gif");
            File.WriteAllText(Path.Combine(galleryDir, "runtime", "demo_bot.gen.js"), "js");
            File.WriteAllText(Path.Combine(galleryDir, "gallery.json"), """{"creatures":[{"id":"demo_bot"},{"id":"other_bot"}]}""");
            File.WriteAllText(Path.Combine(appDataDir, "unite.json"), """{"creatures":[{"id":"demo_bot"},{"id":"other_bot"}]}""");

            // Active laptop training run folder + pipeline state + factory traces
            var runningRunId = "demo_bot_walk_20261217_010000";
            var runFolder = Path.Combine(tempRepo, "unite", "behaviour_runs", runningRunId);
            Directory.CreateDirectory(runFolder);
            File.WriteAllText(Path.Combine(runFolder, "train.log"), "iter 100\n");

            var pipelineRunDir = Path.Combine(tempRepo, BehaviourLaptopTrainer.PipelineStateDir.Replace('/', Path.DirectorySeparatorChar), runningRunId);
            Directory.CreateDirectory(pipelineRunDir);
            File.WriteAllText(Path.Combine(pipelineRunDir, "status.json"), """{"state":"running"}""");

            Directory.CreateDirectory(Path.Combine(tempRepo, "unite", "cloud_runs", "factory_colab_demo_bot_stand_20261217_010000"));
            Directory.CreateDirectory(Path.Combine(tempRepo, "unite", "factory_seeds", "demo_bot__walk"));
            Directory.CreateDirectory(Path.Combine(tempRepo, "unite", ".local", "brains_cache", "demo_bot"));

            var now = DateTimeOffset.UtcNow;
            FactoryPriorities.Save(tempRepo, ["behaviour:demo_bot_walk", "behaviour:other_bot_walk"], now,
                new Dictionary<string, string> { ["behaviour:demo_bot_walk"] = "demo_bot: Walk", ["behaviour:other_bot_walk"] = "other_bot: Walk" });
            FactoryCharacters.Add(tempRepo, "demo_bot", "demo.fbx", "mesh-demo", train: true, now);
            FactoryCharacters.Add(tempRepo, "other_bot", "other.fbx", "mesh-other", train: true, now);

            File.WriteAllText(Path.Combine(scriptsGlobal, "unite_factory.json"), """
                {
                  "characters": {"per_character": {"demo_bot": {"app": "PoBoxUnreal"}, "other_bot": {"app": "PoBoxUnreal"}}},
                  "requests": [{"id": "mesh-demo", "character": "demo_bot"}, {"id": "mesh-other", "character": "other_bot"}]
                }
                """);
            var statusPath = Path.Combine(tempRepo, FactoryStatusReader.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(statusPath)!);
            File.WriteAllText(statusPath, """
                {
                  "version": 1,
                  "factory": {"mode": "training", "lanes": [{"id": "cloud", "creature": "demo_bot", "skill": "walk"}]},
                  "training": [{"run_id": "factory_demo_bot_walk_1", "creature": "demo_bot", "behaviour": "demo_bot_walk", "device": "laptop_cpu"}],
                  "queue": [{"id": "behaviour:demo_bot_walk", "creature": "demo_bot"}, {"id": "behaviour:other_bot_walk", "creature": "other_bot"}],
                  "recent": [{"behaviour": "demo_bot_walk", "run_id": "factory_demo_bot_walk_1"}]
                }
                """);
            var statePath = Path.Combine(tempRepo, FactoryStatusReader.StateRelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllText(statePath, """
                {
                  "characters": {"demo_bot": {"file": "demo.fbx"}, "other_bot": {"file": "other.fbx"}},
                  "best_seeds": {"demo_bot/walk": "run1", "other_bot/walk": "run2"},
                  "attempt_resets": {"demo_bot/walk": 2, "other_bot/walk": 1},
                  "runs": {
                    "factory_demo_bot_walk_1": {"plan": {"creature": "demo_bot", "skill": "walk"}},
                    "factory_other_bot_walk_1": {"plan": {"creature": "other_bot", "skill": "walk"}}
                  },
                  "launched": ["factory_demo_bot_walk_1", "factory_other_bot_walk_1"]
                }
                """);

            // Wire up services against the temp repo + in-memory stores
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["UniteCreatures:Enabled"] = "false",
                })
                .Build();
            var env = new FakeWebHostEnvironment(tempRepo);
            var dataStore = new GlobalDataStore(appDataDir);
            // Warm cache before delete so we verify invalidation too
            dataStore.LoadUnite().Creatures.Select(c => c.Id).Should().Contain("demo_bot");

            using var store = UniteBehaviourStore.CreateInMemoryForTests(NullLogger<UniteBehaviourStore>.Instance, config);
            using var eventLog = UniteEventLog.CreateInMemoryForTests(NullLogger<UniteEventLog>.Instance, config);
            var httpFactory = new StubHttpClientFactory();
            var cred = new StubTokenCredential();
            var local = new LocalTrainingService(env);
            using var archive = new UniteRunArchive(config, cred, NullLogger<UniteRunArchive>.Instance);
            var laptop = new BehaviourLaptopTrainer(env, local, TimeProvider.System, new StubHubContext(), archive, NullLogger<BehaviourLaptopTrainer>.Instance);
            var cloud = new GcpTrainingService(httpFactory, config, env, dataStore, NullLogger<GcpTrainingService>.Instance);
            var cloudModels = new UniteCloudCreatures(config, cred, NullLogger<UniteCloudCreatures>.Instance);
            var cloudBrains = new UniteCloudBrains(config, cred, NullLogger<UniteCloudBrains>.Instance);
            var tools = new UniteToolsClient(httpFactory, config, NullLogger<UniteToolsClient>.Instance);
            var benchmarks = new BenchmarkService(local, laptop, TimeProvider.System, NullLogger<BenchmarkService>.Instance);
            var history = new UniteHistoryService(store, eventLog, dataStore, config, TimeProvider.System, NullLogger<UniteHistoryService>.Instance);
            var wiper = new TrainingWiper(store, cloud, laptop, local, cloudModels, cloudBrains, tools, benchmarks, dataStore,
                TimeProvider.System, history, NullLogger<TrainingWiper>.Instance);

            // Seed behaviours: 1 training, 1 complete, 1 not trained for demo_bot; 1 for other_bot.
            await store.AddAsync(new UniteBehaviourRecord
            {
                Id = "demo_bot_walk",
                Creature = "demo_bot",
                Skill = "demo_only_skill",
                Title = "Demo Walk",
                Status = BehaviourStatuses.InProgress,
                UpdatedAt = now,
            });
            await store.SaveSessionAsync(new UniteBehaviourSession
            {
                BehaviourId = "demo_bot_walk",
                RunId = runningRunId,
                Target = TrainingTargets.Laptop,
                State = SessionStates.Running,
                Checkpoint = $"{BehaviourTrainingPlan.LaptopRunFolder(runningRunId)}/checkpoint.pt",
                StartedAt = now.AddMinutes(-2),
            });
            await store.AddAsync(new UniteBehaviourRecord
            {
                Id = "demo_bot_stand",
                Creature = "demo_bot",
                Skill = "shared_ai_skill",
                Title = "Demo Stand",
                Status = BehaviourStatuses.Complete,
                LatestVersion = 1,
                UpdatedAt = now,
            });
            await store.AddAsync(new UniteBehaviourRecord
            {
                Id = "demo_bot_idle",
                Creature = "demo_bot",
                Skill = "stand",
                Title = "Demo Idle",
                Status = BehaviourStatuses.NotTrained,
                UpdatedAt = now,
            });
            await store.AddAsync(new UniteBehaviourRecord
            {
                Id = "other_bot_stand",
                Creature = "other_bot",
                Skill = "shared_ai_skill",
                Title = "Other Stand",
                Status = BehaviourStatuses.NotTrained,
                UpdatedAt = now,
            });

            // Seed 2 AI skills: one exclusive to demo_bot, one shared with other_bot.
            await store.SaveSkillAsync(new UniteGeneratedSkillRecord { SkillId = "demo_only_skill", Label = "Demo Only", Base = "stand", Code = "def reward(): return 0", UpdatedAt = now });
            await store.SaveSkillAsync(new UniteGeneratedSkillRecord { SkillId = "shared_ai_skill", Label = "Shared", Base = "stand", Code = "def reward(): return 0", UpdatedAt = now });

            // 1. Protected R1 refused with 409
            var r1Outcome = await wiper.DeleteModelAsync(UniteCreatures.R1, force: true);
            r1Outcome.Status.Should().Be(StatusCodes.Status409Conflict);

            // 2. Nonexistent model refused with 404
            var missingOutcome = await wiper.DeleteModelAsync("no_such_model", force: true);
            missingOutcome.Status.Should().Be(StatusCodes.Status404NotFound);

            // 3. Delete demo_bot while it has an active Running training session + Complete + NotTrained behaviors
            var outcome = await wiper.DeleteModelAsync("demo_bot", force: true);
            outcome.Status.Should().Be(StatusCodes.Status200OK, outcome.Problem ?? "");
            outcome.Result.Should().NotBeNull();
            outcome.Result!.Models.Should().Contain("demo_bot");
            outcome.Result.Behaviours.Should().BeEquivalentTo(["Demo Walk", "Demo Stand", "Demo Idle"]);
            outcome.Result.Runs.Should().Be(1);

            // Behaviours & orphaned skills cleaned; other_bot & shared skill kept
            var remainingBehaviours = await store.ListAsync();
            remainingBehaviours!.Select(b => b.Id).Should().Equal("other_bot_stand");
            (await store.GetSkillAsync("demo_only_skill")).Outcome.Should().Be(UniteBehaviourWrite.Missing);
            (await store.GetSkillAsync("shared_ai_skill")).Outcome.Should().Be(UniteBehaviourWrite.Ok);

            // Files, run folders, pipeline state, caches, and factory state cleaned
            Directory.Exists(Path.Combine(creaturesDir, "demo_bot")).Should().BeFalse();
            Directory.Exists(Path.Combine(creaturesDir, "other_bot")).Should().BeTrue();
            Directory.Exists(runFolder).Should().BeFalse();
            Directory.Exists(pipelineRunDir).Should().BeFalse();
            Directory.Exists(Path.Combine(tempRepo, "unite", "cloud_runs", "factory_colab_demo_bot_stand_20261217_010000")).Should().BeFalse();
            Directory.Exists(Path.Combine(tempRepo, "unite", "factory_seeds", "demo_bot__walk")).Should().BeFalse();
            Directory.Exists(Path.Combine(tempRepo, "unite", ".local", "brains_cache", "demo_bot")).Should().BeFalse();

            FactoryPriorities.Read(tempRepo)!.Order.Should().Equal("behaviour:other_bot_walk");
            FactoryCharacters.Read(tempRepo).Keys.Should().Equal("other_bot");
            var refreshedFactory = FactoryStatusReader.ReadFile(tempRepo);
            refreshedFactory.Training.Should().BeEmpty();
            refreshedFactory.Factory.Mode.Should().Be("idle");
            refreshedFactory.Queue.Select(q => q.Id).Should().Equal("behaviour:other_bot_walk");
            refreshedFactory.Recent.Should().BeEmpty();

            using (var stateDoc = JsonDocument.Parse(File.ReadAllText(statePath)))
            {
                var sRoot = stateDoc.RootElement;
                sRoot.GetProperty("characters").EnumerateObject().Select(p => p.Name).Should().Equal("other_bot");
                sRoot.GetProperty("best_seeds").EnumerateObject().Select(p => p.Name).Should().Equal("other_bot/walk");
                sRoot.GetProperty("attempt_resets").EnumerateObject().Select(p => p.Name).Should().Equal("other_bot/walk");
                sRoot.GetProperty("runs").EnumerateObject().Select(p => p.Name).Should().Equal("factory_other_bot_walk_1");
                sRoot.GetProperty("launched").EnumerateArray().Select(e => e.GetString()).Should().Equal("factory_other_bot_walk_1");
            }

            // Cache invalidated immediately
            dataStore.LoadUnite().Creatures.Select(c => c.Id).Should().Equal("other_bot");
            JsonDocument.Parse(File.ReadAllText(Path.Combine(scriptsGlobal, "unite_factory.json")))
                .RootElement.GetProperty("requests").EnumerateArray()
                .Select(r => r.GetProperty("id").GetString())
                .Should().Equal("mesh-other");
        }
        finally
        {
            if (Directory.Exists(tempRepo))
                Directory.Delete(tempRepo, recursive: true);
        }
    }

    private sealed class FakeWebHostEnvironment(string contentRoot) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "PoPunkouterSoftware.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRoot;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new OfflineHttpHandler());

        private sealed class OfflineHttpHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    private sealed class StubTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException("No network tokens in offline unit tests.");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException("No network tokens in offline unit tests.");
    }

    private sealed class StubHubContext : IHubContext<RefreshHub>
    {
        public IHubClients Clients { get; } = new StubHubClients();
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class StubHubClients : IHubClients
    {
        private static readonly IClientProxy Proxy = new StubClientProxy();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }

    private sealed class StubClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

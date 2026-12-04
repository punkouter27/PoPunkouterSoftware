using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Integration;

/// <summary>
/// The <c>/api/global/*</c> surface: signed-in only, and reading the committed snapshot.
/// The unit tier proves the files parse; this tier proves the host wires them up behind the
/// same authentication boundary as /azure and /users.
/// </summary>
public class GlobalEndpointsTests(TestWebApp app) : IClassFixture<TestWebApp>
{
    private static readonly string[] Routes =
    [
        "/api/global/summary",
        "/api/global/home",
        "/api/global/fleet",
        "/api/global/vault",
        "/api/global/brains",
        "/api/global/unite-adoption",
        "/api/global/lessons",
        "/api/global/readiness",
        "/api/global/briefing",
        "/api/global/rl",
        "/api/global/queue",
        "/api/global/standards",
        "/api/global/unite",
        "/api/global/run-reports",
        "/api/global/behaviours",
        "/api/global/results",
    ];

    private static HttpClient SignedIn(TestWebApp app)
    {
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Fake-User", "global-tests");
        client.DefaultRequestHeaders.Add("X-Management-Request", "1");
        return client;
    }

    private async Task GlobalEndpoints_RejectAnonymousRequests(string path)
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Location.Should().BeNull();
    }

    private async Task Snapshot_IsCopiedNextToTheApp()
    {
        var env = app.Services.GetRequiredService<IHostEnvironment>();
        var dir = Path.Combine(env.ContentRootPath, "App_Data", "global");

        Directory.Exists(dir).Should().BeTrue(
            $"the GLOBAL snapshot must be deployed with the app; looked in {dir}");
        File.Exists(Path.Combine(dir, "fleet.json")).Should().BeTrue();
    }

    private async Task EveryGlobalRoute_AnswersSignedIn()
    {
        using var client = SignedIn(app);

        foreach (var route in Routes)
        {
            var response = await client.GetAsync(route);
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"{route} answered {(int)response.StatusCode}");
        }
    }

    private async Task Summary_ReportsTheCommittedFleet()
    {
        using var client = SignedIn(app);

        var summary = await client.GetFromJsonAsync("/api/global/summary", GlobalJsonContext.Default.GlobalSummaryDto);

        summary.Should().NotBeNull();
        summary!.RepoCount.Should().BeGreaterThan(0);
        summary.LessonsCount.Should().BeGreaterThan(0);
        summary.Generated.Should().NotBeNull();
    }

    private async Task Fleet_ReturnsTheRepoList()
    {
        using var client = SignedIn(app);

        var fleet = await client.GetFromJsonAsync("/api/global/fleet", GlobalJsonContext.Default.GlobalFleetDto);

        fleet.Should().NotBeNull();
        fleet!.Repos.Should().NotBeEmpty();
        fleet.Repos.Should().OnlyContain(r => r.Name.Length > 0);
    }

    private async Task Vault_GroupsBrainsBySocket()
    {
        using var client = SignedIn(app);

        var vault = await client.GetFromJsonAsync("/api/global/vault", GlobalJsonContext.Default.GlobalVaultDto);

        vault.Should().NotBeNull();
        vault!.Sockets.Should().NotBeEmpty();
        vault.Brains.Should().OnlyContain(b => b.Socket.Length > 0);
        vault.Brains.Should().OnlyContain(b => b.Unite == GlobalUniteStatus.Portable || b.Unite == GlobalUniteStatus.Dev || b.Unite == GlobalUniteStatus.None);
    }

    private async Task Rl_CarriesWhatToTrainNextAndEachRepoLatestBrain()
    {
        using var client = SignedIn(app);

        var rl = await client.GetFromJsonAsync("/api/global/rl", GlobalJsonContext.Default.GlobalRlDto);

        rl.Should().NotBeNull();
        rl!.TrainNext.Should().NotBeEmpty().And.BeInDescendingOrder(b => b.Urgency);
        rl.Repos.Should().Contain(r => r.VaultBrains > 0 && r.LatestBrain != null);
    }

    private async Task Brains_ListsTheStoreTheR1BacklogAndPoTargets()
    {
        using var client = SignedIn(app);

        var brains = await client.GetFromJsonAsync("/api/global/brains", GlobalJsonContext.Default.GlobalBrainsDto);

        brains.Should().NotBeNull();
        brains!.Generated.Should().NotBeNull();
        // the store may be empty (UNITE v3, 2026-12-02: every v1/v2 brain was removed and no v3 brain exists yet)
        brains.Brains.Should().OnlyContain(b => b.PolicySha256.Length == 64 && b.Name.Length > 0);
        brains.Skills.Should().Contain(s => s.Creature == "unitree_r1_a5" && s.Skill == "stand");
        brains.Skills.Should().OnlyContain(s => s.NextAction.Length > 0);
        brains.TargetRepos.Should().NotBeEmpty().And.OnlyContain(r => r.StartsWith("Po", StringComparison.Ordinal));
    }

    // The test host has no table storage, so the list is the crawl seed, flagged as not saved.
    private async Task Behaviours_FallBackToTheR1SeedWhenTheTableIsUnreachable()
    {
        using var client = SignedIn(app);

        var list = await client.GetFromJsonAsync("/api/global/behaviours", GlobalJsonContext.Default.UniteBehaviourListDto);

        list.Should().NotBeNull();
        list!.Saved.Should().BeFalse();
        list.Crawled.Should().NotBeNull();
        list.Behaviours.Select(b => b.Skill).Should().Contain(["stand", "walk"]);
        list.Behaviours.Should().OnlyContain(b => b.Creature == "unitree_r1_a5" && b.Status != BehaviourStatuses.Complete);
    }

    // Without table storage: a bad form is still a 400 with field errors (validation runs first), a good one is a
    // 503 that says nothing was saved, and anonymous writes are refused.
    private async Task Behaviours_ValidateFirst_ThenSay503WhenNothingCanBeSaved()
    {
        using var anonymous = app.CreateClient(new() { AllowAutoRedirect = false });
        var good = new UniteBehaviourEditRequest { Id = "r1_wave", Skill = "wave", Title = "Wave", Importance = 4, Requirements = "Wave." };
        (await anonymous.PostAsJsonAsync("/api/global/behaviours", good, GlobalJsonContext.Default.UniteBehaviourEditRequest))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var client = SignedIn(app);
        var bad = new UniteBehaviourEditRequest { Id = "R1 Wave", Skill = "wave", Title = "", Importance = 0, Requirements = "x" };
        var invalid = await client.PostAsJsonAsync("/api/global/behaviours", bad, GlobalJsonContext.Default.UniteBehaviourEditRequest);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await invalid.Content.ReadAsStringAsync()).Should().Contain("Id").And.Contain("Title").And.Contain("Importance");

        var unsaved = await client.PostAsJsonAsync("/api/global/behaviours", good, GlobalJsonContext.Default.UniteBehaviourEditRequest);
        unsaved.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await unsaved.Content.ReadAsStringAsync()).Should().Contain("nothing was saved");

        // Training (slice 3): owner-only, and nothing can start or be read without the table.
        var train = new BehaviourTrainRequest { Target = TrainingTargets.Cloud, Dry = true };
        (await anonymous.PostAsJsonAsync("/api/global/behaviours/r1_walk/train", train, GlobalJsonContext.Default.BehaviourTrainRequest))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync("/api/global/behaviours/r1_walk/stop", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/api/global/behaviours/r1_walk")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await client.PostAsJsonAsync("/api/global/behaviours/r1_walk/train", train, GlobalJsonContext.Default.BehaviourTrainRequest))
            .StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    // Step 4 · Results without table storage: the list answers (empty, with the reason) and offers only the UNITE
    // consumer repos; Export to repo refuses an unknown repo (400), a brain not in the shared store or legacy (409, "Mark
    // Complete first"), and, for a stored brain, any host that is not the PC (409). Nothing runs here.
    private async Task Results_ListWithoutTheTable_AndExportToRepoRefusesBeforeRunningAnything()
    {
        using var anonymous = app.CreateClient(new() { AllowAutoRedirect = false });
        var request = new BrainExportRequest { Repo = "PoBoxUnreal" };
        (await anonymous.PostAsJsonAsync("/api/global/brains/r1_walk_v1/export-to-repo", request, GlobalJsonContext.Default.BrainExportRequest))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var client = SignedIn(app);
        var results = await client.GetFromJsonAsync("/api/global/results", GlobalJsonContext.Default.BehaviourResultsDto);
        results!.Results.Should().BeEmpty();
        results.Note.Should().Contain("cannot be reached");
        results.CanExport.Should().BeFalse();
        results.CanComplete.Should().BeFalse();
        results.Targets.Select(t => t.Repo).Should().BeEquivalentTo(
            "PoBoxUnreal", "PoHillKingUnreal", "PoBasketballUnreal", "PoRaceUnreal", "PoSlapUnreal", "PoRobotTrain");

        async Task<(HttpStatusCode Status, string Body)> Export(string brain, string repo)
        {
            var resp = await client.PostAsJsonAsync($"/api/global/brains/{Uri.EscapeDataString(brain)}/export-to-repo",
                new BrainExportRequest { Repo = repo }, GlobalJsonContext.Default.BrainExportRequest);
            return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
        }

        foreach (var repo in new[] { "", "PoHillKing", "../PoBoxUnreal", @"C:\Windows", "poboxunreal" })
            (await Export("r1_walk_v1", repo)).Status.Should().Be(HttpStatusCode.BadRequest, $"'{repo}' is not a target repo");

        var missing = await Export("r1_walk_v999", "PoBoxUnreal");
        missing.Status.Should().Be(HttpStatusCode.Conflict);
        missing.Body.Should().Contain("Mark Complete first");

        var store = (await client.GetFromJsonAsync("/api/global/brains", GlobalJsonContext.Default.GlobalBrainsDto))!.Brains;
        if (store.FirstOrDefault(b => b.Status == "legacy") is { } legacy)
            (await Export(legacy.Name, "PoBoxUnreal")).Body.Should().Contain("legacy");
        if (store.FirstOrDefault(b => b.Status != "legacy") is { } stored)
        {
            var offPc = await Export(stored.Name, "PoRobotTrain");
            offPc.Status.Should().Be(HttpStatusCode.Conflict);
            offPc.Body.Should().Contain("runs on the PC");
        }
    }

    private async Task Brains_SendsCamelCaseOnTheWire()
    {
        using var client = SignedIn(app);

        var text = await client.GetStringAsync("/api/global/brains");

        text.Should().Contain("\"targetRepos\"").And.Contain("\"nextAction\"").And.Contain("\"storeBrains\"");
        text.Should().NotContain("\"blob\"", "the store's blob paths are not part of the page");
    }

    private async Task UniteAdoption_ListsEveryRepoWithCheckEvidenceInCamelCase()
    {
        using var client = SignedIn(app);

        var adoption = await client.GetFromJsonAsync("/api/global/unite-adoption", GlobalJsonContext.Default.GlobalAdoptionDto);

        adoption.Should().NotBeNull();
        adoption!.Generated.Should().NotBeNull();
        adoption.Repos.Should().NotBeEmpty().And.OnlyContain(r => r.Name.Length > 0 && r.Checks.Count == adoption.Checks.Count);
        adoption.Summary.RlRepos.Should().BeGreaterThan(0);
        adoption.Summary.OnUnite.Should().BeLessThanOrEqualTo(adoption.Summary.RlRepos);
        adoption.Repos.SelectMany(r => r.Checks).Where(c => c.Ok).Should().OnlyContain(c => !string.IsNullOrEmpty(c.Evidence));

        var text = await client.GetStringAsync("/api/global/unite-adoption");
        text.Should().Contain("\"onUnite\"").And.Contain("\"rlRepos\"").And.NotContain("\"on_unite\"");
    }

    private async Task Unite_ListsTheSixCreatures()
    {
        using var client = SignedIn(app);

        var unite = await client.GetFromJsonAsync("/api/global/unite", GlobalJsonContext.Default.GlobalUniteDto);

        // Every UNITE model folder (built-in and imported from a rigged mesh) is catalogued, so the count grows with them.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PoPunkouterSoftware.slnx")))
            dir = dir.Parent;
        var folders = Directory.GetDirectories(Path.Combine(dir!.FullName, "docs", "unite", "creatures"))
            .Count(d => File.Exists(Path.Combine(d, "contract.json")));

        unite.Should().NotBeNull();
        unite!.Creatures.Should().HaveCount(folders);
        unite.Brains.Should().NotBeNull();
    }

    private async Task Queue_ListsTheTrainingJobsWithTheirCrawlCheck()
    {
        using var client = SignedIn(app);

        var queue = await client.GetFromJsonAsync("/api/global/queue", GlobalJsonContext.Default.GlobalQueueDto);

        queue.Should().NotBeNull();
        queue!.Generated.Should().NotBeNull();
        queue.Jobs.Should().NotBeEmpty();
        queue.Jobs.Should().OnlyContain(j => !string.IsNullOrEmpty(j.Id) && !string.IsNullOrEmpty(j.Command));
        queue.Jobs.Should().OnlyContain(j => j.Missing != null, "the crawl checks every job's requirements");
    }

    private async Task Home_CarriesFreshnessAttentionTrendAndBenchmarks()
    {
        using var client = SignedIn(app);

        var home = await client.GetFromJsonAsync("/api/global/home", GlobalJsonContext.Default.GlobalHomeDto);

        home!.FleetGenerated.Should().NotBeNull();
        home.Trend.Should().HaveCountGreaterThan(1, "the committed station timeline holds GLOBAL's crawl history");
        home.Now.Brains.Should().BeGreaterThan(0);
        home.Benchmarks.Should().NotBeEmpty();
        home.Attention.Should().OnlyContain(a => a.Text.Length > 0 && a.Href.StartsWith('/') || a.Href.StartsWith('#'));
        home.Attention.Select(a => a.Severity).Should().OnlyContain(s => s == "fix" || s == "check" || s == "info");
    }

    private async Task Queue_ListsTheCloudJobs()
    {
        using var client = SignedIn(app);

        var queue = await client.GetFromJsonAsync("/api/global/queue", GlobalJsonContext.Default.GlobalQueueDto);

        queue!.CloudJobs.Should().NotBeEmpty();
        queue.CloudJobs.Should().OnlyContain(j => j.Id.Length > 0 && !string.IsNullOrEmpty(j.Command));
        queue.LocalTrainingAvailable.Should().BeFalse("Testing environment must not expose local training");
        queue.CloudProject.Should().Be("po-rl-training-7106");
        queue.CloudJobs.Should().Contain(j => j.Device == "cpu", "the project has CPU quota, so at least one job can launch");
        queue.CloudSettings!.Profiles.Keys.Should().Contain(["cpu", "gpu"]);
        queue.CloudJobs.Should().OnlyContain(j => j.Repo == "PoPunkouterSoftware", "cloud jobs come only from this repo's UNITE tools");
        queue.Discovered.Should().OnlyContain(d => d.JobIds.Any(id => queue.Jobs.Any(j => j.Id == id) || queue.CloudJobs.Any(c => c.Id == id)),
            "only trainers behind a queue job are listed; apps' own trainers are not offered");
    }

    private async Task TrainCloud_CpuDryRun_ShowsACpuSpotVmThatClonesTheUniteRepo()
    {
        using var client = SignedIn(app);

        var resp = await client.PostAsJsonAsync(
            "/api/global/train/cloud",
            new CloudTrainRequest { Action = "run", JobId = "unite_r1_stand_release", Hours = 1, Dry = true },
            GlobalJsonContext.Default.CloudTrainRequest);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainActionResponse);
        result!.Ok.Should().BeTrue();
        result.Output.Should().Contain("Spot CPU").And.Contain("c2d-highcpu-8").And.Contain("ubuntu-2204-lts");
        result.Output.Should().Contain("PoPunkouterSoftware.git", "every cloud job trains with this repo's UNITE tools");
        result.Output.Should().Contain("unite_train.py");
        result.Output.Should().NotContain("nvidia-smi");
    }

    private async Task TrainCloud_AnAppsOwnJob_IsRefused()
    {
        using var client = SignedIn(app);

        var resp = await client.PostAsJsonAsync(
            "/api/global/train/cloud",
            new CloudTrainRequest { Action = "run", JobId = "bball_queue", Hours = 1, Dry = false },
            GlobalJsonContext.Default.CloudTrainRequest);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainActionResponse);
        result!.Ok.Should().BeFalse();
        result.Output.Should().Contain("not in the catalog", "cloud jobs come only from PoPunkouterSoftware's UNITE tools");
    }

    private async Task TrainCloud_DryRunWorksWithoutGcpCredentials()
    {
        using var client = SignedIn(app);

        var resp = await client.PostAsJsonAsync(
            "/api/global/train/cloud",
            new CloudTrainRequest { Action = "run", JobId = "unite_r1_stand_release", Hours = 2, Dry = true },
            GlobalJsonContext.Default.CloudTrainRequest);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await resp.Content.ReadFromJsonAsync(GlobalJsonContext.Default.TrainActionResponse);
        result.Should().NotBeNull();
        result!.Ok.Should().BeTrue();
        result.RunId.Should().StartWith("unite_r1_stand_release_");
        result.Output.Should().Contain("DRY RUN");
        result.Output.Should().Contain("unite_train.py --creature unitree_r1_a5 --skill stand");
    }

    private async Task TrainLocal_IsRejectedOutsideDevelopment()
    {
        using var client = SignedIn(app);

        var resp = await client.PostAsJsonAsync(
            "/api/global/train/local",
            new LocalTrainRequest { Jobs = [new LocalHelperQueueItem { Id = "bball_queue", Hours = 1 }] },
            GlobalJsonContext.Default.LocalTrainRequest);

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task Standards_ReturnTheCommittedDocuments()
    {
        using var client = SignedIn(app);

        var standards = await client.GetFromJsonAsync("/api/global/standards", GlobalJsonContext.Default.GlobalStandardsDto);

        standards!.Documents.Should().NotBeEmpty();
        standards.Documents.Should().OnlyContain(d => d.Title.Length > 0 && d.Markdown.Length > 0 && d.Group.Length > 0);
    }

    private async Task OwnerPages_RedirectAnonymousVisitorsToSignIn(string path)
    {
        using var anonymous = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await anonymous.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Contain("/signin");
    }

    // CSP locks connect-src strictly to 'self' now that the separate loopback helper is retired.
    private async Task ContentSecurityPolicy_LocksConnectSrcToSelf()
    {
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync("/");

        var csp = string.Join(" ", response.Headers.GetValues("Content-Security-Policy"));
        csp.Should().Contain("connect-src 'self'");
        csp.Should().NotContain("127.0.0.1:5050").And.NotContain("connect-src *").And.NotContain("http://localhost");
        csp.Should().Contain("img-src 'self' data: blob: https://raw.githubusercontent.com https://media.githubusercontent.com");
        response.Headers.GetValues("Cross-Origin-Resource-Policy").Should().ContainSingle().Which.Should().Be("same-origin");
        response.Headers.GetValues("X-Permitted-Cross-Domain-Policies").Should().ContainSingle().Which.Should().Be("none");
    }

    private async Task Pages_RequireSignInAndRenderTheirHeading()
    {
        using var anonymous = app.CreateClient(new() { AllowAutoRedirect = false });
        var redirect = await anonymous.GetAsync("/global");
        redirect.StatusCode.Should().Be(HttpStatusCode.Redirect);
        redirect.Headers.Location!.OriginalString.Should().Contain("/signin");

        using var signedIn = SignedIn(app);
        var page = await signedIn.GetAsync("/global");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await page.Content.ReadAsStringAsync()).Should().Contain("Global");
    }

    [Fact]
    public async Task GlobalEndpointsTests_Group01()
    {
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/summary"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/home"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/fleet"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/vault"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/brains"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/unite-adoption"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/lessons"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/readiness"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/briefing"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/rl"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/queue"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/training/status"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/standards"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/unite"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/run-reports"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/behaviours"));
        await Step.RunAsync("GlobalEndpoints_RejectAnonymousRequests", () => GlobalEndpoints_RejectAnonymousRequests("/api/global/results"));
        await Step.RunAsync("Snapshot_IsCopiedNextToTheApp", () => Snapshot_IsCopiedNextToTheApp());
        await Step.RunAsync("EveryGlobalRoute_AnswersSignedIn", () => EveryGlobalRoute_AnswersSignedIn());
        await Step.RunAsync("Summary_ReportsTheCommittedFleet", () => Summary_ReportsTheCommittedFleet());
        await Step.RunAsync("Fleet_ReturnsTheRepoList", () => Fleet_ReturnsTheRepoList());
    }

    [Fact]
    public async Task GlobalEndpointsTests_Group02()
    {
        await Step.RunAsync("Vault_GroupsBrainsBySocket", () => Vault_GroupsBrainsBySocket());
        await Step.RunAsync("Rl_CarriesWhatToTrainNextAndEachRepoLatestBrain", () => Rl_CarriesWhatToTrainNextAndEachRepoLatestBrain());
        await Step.RunAsync("Brains_ListsTheStoreTheR1BacklogAndPoTargets", () => Brains_ListsTheStoreTheR1BacklogAndPoTargets());
        await Step.RunAsync("Brains_SendsCamelCaseOnTheWire", () => Brains_SendsCamelCaseOnTheWire());
        await Step.RunAsync("Behaviours_FallBackToTheR1SeedWhenTheTableIsUnreachable", () => Behaviours_FallBackToTheR1SeedWhenTheTableIsUnreachable());
        await Step.RunAsync("Behaviours_ValidateFirst_ThenSay503WhenNothingCanBeSaved", () => Behaviours_ValidateFirst_ThenSay503WhenNothingCanBeSaved());
        await Step.RunAsync("Results_ListWithoutTheTable_AndExportToRepoRefusesBeforeRunningAnything", () => Results_ListWithoutTheTable_AndExportToRepoRefusesBeforeRunningAnything());
    }

    [Fact]
    public async Task GlobalEndpointsTests_Group03()
    {
        await Step.RunAsync("UniteAdoption_ListsEveryRepoWithCheckEvidenceInCamelCase", () => UniteAdoption_ListsEveryRepoWithCheckEvidenceInCamelCase());
        await Step.RunAsync("Unite_ListsTheSixCreatures", () => Unite_ListsTheSixCreatures());
        await Step.RunAsync("Queue_ListsTheTrainingJobsWithTheirCrawlCheck", () => Queue_ListsTheTrainingJobsWithTheirCrawlCheck());
        await Step.RunAsync("Home_CarriesFreshnessAttentionTrendAndBenchmarks", () => Home_CarriesFreshnessAttentionTrendAndBenchmarks());
        await Step.RunAsync("Queue_ListsTheCloudJobs", () => Queue_ListsTheCloudJobs());
    }

    [Fact]
    public async Task GlobalEndpointsTests_Group04()
    {
        await Step.RunAsync("TrainCloud_CpuDryRun_ShowsACpuSpotVmThatClonesTheUniteRepo", () => TrainCloud_CpuDryRun_ShowsACpuSpotVmThatClonesTheUniteRepo());
        await Step.RunAsync("TrainCloud_AnAppsOwnJob_IsRefused", () => TrainCloud_AnAppsOwnJob_IsRefused());
        await Step.RunAsync("TrainCloud_DryRunWorksWithoutGcpCredentials", () => TrainCloud_DryRunWorksWithoutGcpCredentials());
        await Step.RunAsync("TrainLocal_IsRejectedOutsideDevelopment", () => TrainLocal_IsRejectedOutsideDevelopment());
    }

    [Fact]
    public async Task GlobalEndpointsTests_Group05()
    {
        await Step.RunAsync("Standards_ReturnTheCommittedDocuments", () => Standards_ReturnTheCommittedDocuments());
        await Step.RunAsync("OwnerPages_RedirectAnonymousVisitorsToSignIn", () => OwnerPages_RedirectAnonymousVisitorsToSignIn("/global/behaviours"));
        await Step.RunAsync("OwnerPages_RedirectAnonymousVisitorsToSignIn", () => OwnerPages_RedirectAnonymousVisitorsToSignIn("/global/contract"));
        await Step.RunAsync("OwnerPages_RedirectAnonymousVisitorsToSignIn", () => OwnerPages_RedirectAnonymousVisitorsToSignIn("/global/brains"));
        await Step.RunAsync("OwnerPages_RedirectAnonymousVisitorsToSignIn", () => OwnerPages_RedirectAnonymousVisitorsToSignIn("/global/fleet"));
        await Step.RunAsync("ContentSecurityPolicy_LocksConnectSrcToSelf", () => ContentSecurityPolicy_LocksConnectSrcToSelf());
        await Step.RunAsync("Pages_RequireSignInAndRenderTheirHeading", () => Pages_RequireSignInAndRenderTheirHeading());
    }

}

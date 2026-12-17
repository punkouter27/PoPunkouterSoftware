using System.Net;
using System.Text;
using PoPunkouterSoftware.Client;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Unit;

public class TrainingClientTests
{
    private sealed class ResponseHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"status":401,"detail":"Microsoft sign-in is required."}""", "Microsoft sign-in is required.")]
    [InlineData(HttpStatusCode.BadRequest, """{"ok":false,"output":"No jobs selected."}""", "No jobs selected.")]
    [InlineData(HttpStatusCode.OK, """{"ok":true,"output":"Started."}""", "Started.")]
    public async Task TrainingAction_ReturnsTheResponseMessage(HttpStatusCode status, string json, string expected)
    {
        using var http = new HttpClient(new ResponseHandler(status, json)) { BaseAddress = new Uri("http://localhost") };
        var client = new PortfolioApiClient(http);

        var result = await client.StopBehaviourAsync("b1");

        result.Output.Should().Be(expected);
        result.Ok.Should().Be(status == HttpStatusCode.OK);
    }

    // UNITE Home's journey (owner, 2026-12-10): which stage a row stands on, where a run starts by default, and the
    // links between UNITE Home and The Playground. Pure rules, one place each.
    [Fact]
    public void UniteJourney_StagesDefaultsAndPlaygroundLinks()
    {
        static UniteInventoryItemDto Row(string status = "Not trained", string sha = "", string published = "", string publishedSha = "",
            bool inStore = false, bool inPlayground = false, Dictionary<string, bool>? corners = null, List<string>? apps = null) => new()
            {
                Category = UniteInventoryCategories.Behaviour,
                Id = "crawl_worm3",
                BehaviourId = "crawl_worm3",
                Status = status,
                PolicySha256 = sha,
                PublishedBrain = published,
                PublishedSha256 = publishedSha,
                InStore = inStore,
                InPlayground = inPlayground,
                Corners = corners ?? [],
                DeployedTo = apps ?? [],
            };
        static string States(UniteInventoryItemDto row) => string.Join(' ', UniteStages.For(row).Select(s => s.State));

        // nothing trained: Train is the one stage to work on
        States(Row()).Should().Be("Done Current Todo Todo");
        UniteStages.Next(Row()).Should().Be(UniteStages.Train);
        States(Row(status: "Training")).Should().Be("Done Current Todo Todo", "a running run keeps Train current");

        // a brain with a failed test condition: Test needs fixing, and says how many passed
        var failed = Row(status: "Trained", sha: "aa", corners: new() { ["nominal"] = true, ["ice"] = false });
        States(failed).Should().Be("Done Done Problem Todo");
        UniteStages.For(failed)[2].Note.Should().Be("1/2");
        UniteStages.Next(failed).Should().Be(UniteStages.Test);
        States(Row(status: "Trained", sha: "aa")).Should().Be("Done Done Current Todo", "no test results yet: watch it");
        var passedAll = Row(status: "Trained", sha: "aa", corners: new() { ["nominal"] = true, ["ice"] = true });
        States(passedAll).Should().Be("Done Done Current Todo", "passing every test is not the end: Mark Complete is");
        UniteStages.For(passedAll)[2].Note.Should().Be("2/2");
        UniteStages.Next(passedAll).Should().Be(UniteStages.Test);

        // marked Complete: Ship is next from the behaviour's OWN row (it carries its brain), then done once it is somewhere
        var complete = Row(status: "Complete", sha: "aa", published: "crawl_worm3_v1", publishedSha: "AA");
        UniteStages.HasPublished(complete).Should().BeTrue();
        UniteStages.CurrentIsPublished(complete).Should().BeTrue("the hash compare ignores case");
        States(complete).Should().Be("Done Done Done Current");
        States(Row(status: "Complete", sha: "aa", published: "crawl_worm3_v1", publishedSha: "aa", inPlayground: true)).Should().Be("Done Done Done Done");
        UniteStages.For(Row(status: "Complete", sha: "aa", published: "crawl_worm3_v1", publishedSha: "aa", apps: ["PoBoxUnreal"]))[3].Note.Should().Be("1 app");

        // being improved: the newest brain is not the Complete one, so there is something to mark Complete again
        var improving = Row(status: "Complete", sha: "bb", published: "crawl_worm3_v1", publishedSha: "aa");
        UniteStages.CurrentIsPublished(improving).Should().BeFalse();
        UniteStages.For(improving)[2].State.Should().Be(StageState.Current);
        UniteStages.CurrentIsPublished(new UniteInventoryItemDto { Category = UniteInventoryCategories.Brain, InStore = true }).Should().BeTrue();
        UniteStages.IsKnown("watch").Should().BeTrue();
        UniteStages.IsKnown("eval").Should().BeFalse();

        // where a run starts: one rule for the panel, the Create & Train bar and "Fix what you see"
        UniteTrainingDefaults.Target(laptopAvailable: true, isArm64: false).Should().Be(TrainingTargets.Laptop);
        UniteTrainingDefaults.Target(laptopAvailable: true, isArm64: true).Should().Be(TrainingTargets.Cloud);
        UniteTrainingDefaults.Target(laptopAvailable: false, isArm64: false).Should().Be(TrainingTargets.Cloud);
        UniteTrainingDefaults.Target(new UniteBehaviourDetailDto { LaptopAvailable = true, CloudProblem = "No cloud trainer for this skill." })
            .Should().Be(TrainingTargets.Laptop, "Google Cloud would refuse it");
        UniteTrainingDefaults.Target(new UniteBehaviourDetailDto { LaptopAvailable = true, Sessions = [new() { Target = TrainingTargets.Cloud }] })
            .Should().Be(TrainingTargets.Cloud, "a checkpoint lives where it was trained");
        UniteTrainingDefaults.Target(new UniteBehaviourDetailDto { LaptopAvailable = false, Sessions = [new() { Target = TrainingTargets.Laptop }] })
            .Should().Be(TrainingTargets.Cloud, "there is no laptop here");
        UniteTrainingDefaults.Describe(TrainingTargets.Cloud, 3).Should().Contain("3 h").And.Contain("$0.24");
        UniteTrainingDefaults.Describe(TrainingTargets.Laptop, 3).Should().Contain("free");

        // links: UNITE Home -> The Playground by brain name, and back by the behaviour the name carries
        PlaygroundLinks.For("crawl worm_v2").Should().Be("/playground?brain=crawl%20worm_v2");
        PlaygroundLinks.Behaviour("crawl_worm3_v12").Should().Be(("crawl_worm3", 12));
        PlaygroundLinks.Behaviour("move_v_fast_v3").Should().Be(("move_v_fast", 3));
        PlaygroundLinks.Behaviour("r1_walk").Should().BeNull("not a Mark Complete name");
        PlaygroundLinks.Behaviour("_v2").Should().BeNull();
        BehaviourTrainingPanel.FirstLine(string.Join(Environment.NewLine, "", "Saved v2.", "It is in The Playground too.")).Should().Be("Saved v2.");
    }
}

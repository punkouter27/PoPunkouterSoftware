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

    // UNITE Home helpers and links between UNITE Home and The Playground. Pure rules, one place each.
    [Fact]
    public void UniteJourney_HelpersAndPlaygroundLinks()
    {
        static UniteInventoryItemDto Row(string status = "Not trained", string sha = "", string published = "",
            bool inStore = false) => new()
            {
                Category = UniteInventoryCategories.Behaviour,
                Id = "crawl_worm3",
                BehaviourId = "crawl_worm3",
                Status = status,
                PolicySha256 = sha,
                PublishedBrain = published,
                InStore = inStore,
            };

        UniteHomeTree.IsTraining(Row(status: "Training")).Should().BeTrue();
        UniteHomeTree.IsTraining(Row(status: "Running · 42%")).Should().BeTrue();
        UniteHomeTree.IsTraining(Row(status: "Not trained")).Should().BeFalse();

        UniteHomeTree.HasPublished(Row(status: "Complete", sha: "aa", published: "crawl_worm3_v1")).Should().BeTrue();
        UniteHomeTree.HasPublished(Row(status: "Trained", sha: "aa")).Should().BeFalse();
        UniteHomeTree.HasPublished(new UniteInventoryItemDto { Category = UniteInventoryCategories.Brain, InStore = true }).Should().BeTrue();

        // links: UNITE Home -> The Playground by brain name, and back by the behaviour the name carries
        PlaygroundLinks.For("crawl worm_v2").Should().Be("/playground?brain=crawl%20worm_v2");
        PlaygroundLinks.Behaviour("crawl_worm3_v12").Should().Be(("crawl_worm3", 12));
        PlaygroundLinks.Behaviour("move_v_fast_v3").Should().Be(("move_v_fast", 3));
        PlaygroundLinks.Behaviour("r1_walk").Should().BeNull("not a Mark Complete name");
        PlaygroundLinks.Behaviour("_v2").Should().BeNull();
        GlobalFormat.FirstLine(string.Join(Environment.NewLine, "", "Saved v2.", "It is in The Playground too.")).Should().Be("Saved v2.");

        // Bonus 5 hardening check labels and UNITE Home formatting.
        GlobalBrainStore.CornerLabel("shove_hard", "audience_spider8").Should().Be("Heavy shove");
        GlobalBrainStore.CornerLabel("shove_rapid", "audience_spider8").Should().Be("Rapid shoves");
        GlobalBrainStore.CornerLabel("tip_knock", "audience_spider8").Should().Be("Tipping knock");
        GlobalBrainStore.CornerLabel("slip_shove", "audience_spider8").Should().Be("Slippery shove");
        GlobalBrainStore.CornerLabel("rough_slope_shove", "audience_spider8").Should().Be("Slope + rock shove");

        var hardened = new UniteInventoryItemDto
        {
            Category = UniteInventoryCategories.Behaviour,
            ModelId = "audience_spider8",
            Status = "Complete",
            Corners = new Dictionary<string, bool> { ["nominal"] = true, ["friction_lo"] = true, ["push"] = true, ["slope"] = true, ["rough"] = true },
            BonusCorners = new Dictionary<string, bool> { ["rough_slope_shove"] = false, ["shove_hard"] = true, ["shove_rapid"] = true, ["slip_shove"] = true, ["tip_knock"] = true },
        };
        UniteHomeTree.BonusScoreText(hardened).Should().Be("+4/5 bonus");
        UniteHomeTree.StatusDetailLine(hardened).Should().Be("Trained 100% · 5/5 checks passed · +4/5 bonus");
        UniteHomeTree.OrderedBonusCorners(hardened.BonusCorners).Select(kv => kv.Key)
            .Should().Equal("shove_hard", "shove_rapid", "tip_knock", "slip_shove", "rough_slope_shove");

        // TrainingQueueText streamlining: StripRunId, model fallback, Hardening label, and stale WhyNot suppression.
        TrainingQueueText.StripRunId("Play bow (factory colab go2 bow play 20261227 211150)").Should().Be("Play bow");
        var missingCreatureRow = new FactoryQueueDto { Id = "behaviour:racing_cheetah_base_walk", Skill = "base_walk", Title = "Base Walk", Status = "queued" };
        TrainingQueueText.Model(missingCreatureRow).Should().Be("Racing cheetah");
        var hardeningRow = new FactoryQueueDto { Id = "live:go2_bow_play", Creature = "go2", Skill = "bow_play", Status = "training" };
        TrainingQueueText.StatusLabel(hardeningRow, new Dictionary<string, FactoryQueueDto>(), isNext: false, trainingPercent: 62, scoreText: "5/5")
            .Should().Be("Hardening · 62%");
        var staleStatus = new FactoryStatusDto
        {
            HasRun = true,
            Factory = new() { Paused = false, WhyNot = "nothing is queued" },
        };
        TrainingQueueText.WaitingLine(staleStatus, [missingCreatureRow], DateTimeOffset.UtcNow)
            .Should().NotContain("nothing is queued");

        // 8-way RL Matrix combos and multi-brain Playground deep links.
        UniteRlMatrix.Combos.Should().HaveCount(8);
        UniteRlMatrix.Combos.Select(c => (c.UseSuperMimic, c.UseLoRaPeft, c.UseAmpStyle)).Distinct().Should().HaveCount(8);
        UniteRlMatrix.Combos.Select(c => UniteRlMatrix.MakeBehaviourId("robotic_kangaroo_racer", "hold_centre", c.Slug))
            .Should().OnlyContain(id => BehaviourIds.IsValid(id) && UniteRlMatrix.IsMatrixBehaviourId(id));
        UniteRlMatrix.GroupPrefix("racing_panther_hold_centre_mx_all3_cand").Should().Be("racing_panther_hold_centre");
        PlaygroundLinks.ForMany(["a_cand", "b_cand"]).Should().Be("/playground?brains=a_cand%2Cb_cand");
        PlaygroundLinks.Behaviour("racing_panther_hold_centre_mx_all3_cand").Should().Be(("racing_panther_hold_centre_mx_all3", 0));
        UnitePlainText.FormatTrainingTime(49.8).Should().Be("49.8s");
        UnitePlainText.FormatTrainingTime(134).Should().Be("2m 14s");
        UnitePlainText.FormatTrainingTime(4080).Should().Be("1h 8m");
    }
}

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
    }
}

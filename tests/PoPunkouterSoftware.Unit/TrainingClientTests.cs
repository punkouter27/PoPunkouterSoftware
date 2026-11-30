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
    public async Task LocalTraining_ReturnsTheResponseMessage(HttpStatusCode status, string json, string expected)
    {
        using var http = new HttpClient(new ResponseHandler(status, json)) { BaseAddress = new Uri("http://localhost") };
        var client = new PortfolioApiClient(http);

        var result = await client.TrainLocalAsync(new LocalTrainRequest());

        result.Output.Should().Be(expected);
        result.Ok.Should().Be(status == HttpStatusCode.OK);
    }
}

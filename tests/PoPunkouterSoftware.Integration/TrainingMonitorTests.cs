using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PoPunkouterSoftware.Api;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Integration;

public class TrainingMonitorTests(TestWebApp app) : IClassFixture<TestWebApp>
{
    private sealed class LocalEnvironment(string root) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private void LocalRuns_UseLiveProcessAndDetectReusedProcessIds()
    {
        var root = Path.Combine(Path.GetTempPath(), $"po-training-test-{Guid.NewGuid():N}");
        var runsDir = Path.Combine(root, "scripts", "global", ".local", "runs");
        var run = Path.Combine(runsDir, "000-old");
        Directory.CreateDirectory(run);
        try
        {
            File.WriteAllText(Path.Combine(root, "PoPunkouterSoftware.slnx"), "");
            File.WriteAllText(Path.Combine(root, "scripts", "global", "run_gpu_queue.ps1"), "");
            File.WriteAllText(Path.Combine(run, "job.log"), "training progress");
            using var process = Process.GetCurrentProcess();
            var state = new LocalTrainingStateDto
            {
                RunId = "000-old",
                Status = "running",
                Job = "basketball",
                Log = "job.log",
                ProcessId = process.Id,
                ProcessStartedUtc = process.StartTime.ToUniversalTime(),
            };
            var statePath = Path.Combine(run, "status.json");
            void Save() => File.WriteAllText(statePath, JsonSerializer.Serialize(state, GlobalJsonContext.Default.LocalTrainingStateDto));
            Save();
            var service = new LocalTrainingService(new LocalEnvironment(root),
                app.Services.GetRequiredService<GlobalDataStore>(), NullLogger<LocalTrainingService>.Instance);

            var active = service.GetRuns().Should().ContainSingle().Subject;
            active.Status.Should().Be("running");
            active.Log.Should().Be("training progress");

            state.ProcessStartedUtc = state.ProcessStartedUtc.AddMinutes(-1);
            Save();
            service.GetRuns().Should().ContainSingle().Which.Status.Should().Be("interrupted");

            state.ProcessStartedUtc = process.StartTime.ToUniversalTime();
            Save();
            for (var i = 0; i < 31; i++)
            {
                var name = $"new-{i:D2}";
                var dir = Path.Combine(runsDir, name);
                Directory.CreateDirectory(dir);
                var finished = new LocalTrainingStateDto { RunId = name, Status = "finished" };
                File.WriteAllText(Path.Combine(dir, "status.json"),
                    JsonSerializer.Serialize(finished, GlobalJsonContext.Default.LocalTrainingStateDto));
            }
            var runs = service.GetRuns();
            runs.Should().HaveCount(31);
            runs.Should().Contain(r => r.Id == "000-old" && r.Status == "running");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CloudHandler(bool ignoreRange) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var json = uri.Host switch
            {
                "oauth2.googleapis.com" => """{"access_token":"test-token"}""",
                "compute.googleapis.com" when uri.Query.Contains("po-rl", StringComparison.Ordinal) =>
                    """{"items":{"zones/test":{"instances":[{"name":"runner","zone":"zones/test","status":"RUNNING"}]}}}""",
                "compute.googleapis.com" when uri.Query.Contains("pageToken=", StringComparison.Ordinal) =>
                    """{"items":{"zones/test":{"instances":[{"name":"spot-2","zone":"zones/test","status":"STAGING","labels":{"po-job":"two","po-run":"run-2"}}]}}}""",
                "compute.googleapis.com" =>
                    """{"nextPageToken":"next","items":{"zones/test":{"instances":[{"name":"spot-1","zone":"zones/test","status":"RUNNING","labels":{"po-job":"one","po-run":"run-1"}}]}}}""",
                "storage.googleapis.com" => ignoreRange ? new string('x', 16385) : "training is progressing",
                _ => throw new InvalidOperationException($"Unexpected request: {uri.Host}"),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class CloudFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private async Task CloudRuns_IncludePagesLogsAndUnknownRunnerJobs(bool ignoreRange)
    {
        using var key = RSA.Create(2048);
        var keyJson = JsonSerializer.Serialize(new
        {
            client_email = "test@example.invalid",
            private_key = key.ExportPkcs8PrivateKeyPem(),
            token_uri = "https://oauth2.googleapis.com/token",
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gcp:ServiceAccountJson"] = keyJson,
        }).Build();
        using var http = new HttpClient(new CloudHandler(ignoreRange));
        var service = new GcpTrainingService(new CloudFactory(http), config,
            app.Services.GetRequiredService<IWebHostEnvironment>(),
            app.Services.GetRequiredService<GlobalDataStore>(), NullLogger<GcpTrainingService>.Instance);

        var result = await service.GetMonitorAsync(CancellationToken.None);

        result.CloudMessage.Should().BeNull();
        result.Runs.Should().HaveCount(3);
        if (ignoreRange)
            result.Runs.Should().Contain(r => r.Id == "run-1" && r.Log == null && r.Detail!.Contains("did not return the requested tail", StringComparison.Ordinal));
        else
            result.Runs.Should().Contain(r => r.Id == "run-1" && r.Log == "training is progressing");
        result.Runs.Should().Contain(r => r.Id == "run-2" && r.Status == "STAGING");
        result.Runs.Should().Contain(r => r.Id == "runner" && r.Status == "job status unknown");
    }

    [Fact]
    public async Task TrainingMonitorTests_Group01()
    {
        Step.Run("LocalRuns_UseLiveProcessAndDetectReusedProcessIds", () => LocalRuns_UseLiveProcessAndDetectReusedProcessIds());
        await Step.RunAsync("CloudRuns_IncludePagesLogsAndUnknownRunnerJobs", () => CloudRuns_IncludePagesLogsAndUnknownRunnerJobs(false));
        await Step.RunAsync("CloudRuns_IncludePagesLogsAndUnknownRunnerJobs", () => CloudRuns_IncludePagesLogsAndUnknownRunnerJobs(true));
    }

}

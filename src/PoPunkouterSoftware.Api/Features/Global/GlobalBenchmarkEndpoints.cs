using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// <c>/api/global/benchmarks</c>: run short throughput probes across available UNITE compute methods
/// (Laptop NVIDIA GPU, Google Colab GPU, GCP GPU, GCP Spot CPU, Laptop CPU) and persist comparison history.
/// </summary>
internal static class GlobalBenchmarkEndpoints
{
    internal static WebApplication MapGlobalBenchmarkEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/global/benchmarks")
            .WithTags("Global")
            .RequireAuthorization();

        group.MapGet("", async (bool? refresh, BenchmarkService benchmarks, CancellationToken ct) =>
                Results.Ok(await benchmarks.GetSuiteAsync(forceProbe: refresh == true, ct)))
            .WithName("GetGlobalBenchmarks");

        group.MapPost("/run", async (BenchmarkRunRequest body, BenchmarkService benchmarks, CancellationToken ct) =>
            {
                var (suite, problem) = await benchmarks.StartRunAsync(body ?? new BenchmarkRunRequest(), ct);
                return suite is not null
                    ? Results.Accepted("/api/global/benchmarks", suite)
                    : Results.Problem(problem ?? "Could not start benchmark.", statusCode: StatusCodes.Status409Conflict);
            })
            .WithName("RunGlobalBenchmarks")
            .RequireSameOrigin();

        group.MapDelete("/{id}", async (string id, BenchmarkService benchmarks, CancellationToken ct) =>
                await benchmarks.DeleteResultAsync(id, ct)
                    ? Results.Ok(await benchmarks.GetSuiteAsync(forceProbe: false, ct))
                    : Results.Problem("Benchmark result not found.", statusCode: StatusCodes.Status404NotFound))
            .WithName("DeleteGlobalBenchmark")
            .RequireSameOrigin();

        group.MapDelete("", async (BenchmarkService benchmarks, CancellationToken ct) =>
            {
                await benchmarks.ClearHistoryAsync(ct);
                return Results.Ok(await benchmarks.GetSuiteAsync(forceProbe: false, ct));
            })
            .WithName("ClearGlobalBenchmarks")
            .RequireSameOrigin();

        return app;
    }
}

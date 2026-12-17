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

        group.MapGet("", (bool? refresh, BenchmarkService benchmarks) =>
                Results.Ok(benchmarks.GetSuite(forceProbe: refresh == true)))
            .WithName("GetGlobalBenchmarks");

        group.MapPost("/run", (BenchmarkRunRequest body, BenchmarkService benchmarks) =>
            {
                var (suite, problem) = benchmarks.StartRun(body ?? new BenchmarkRunRequest());
                return suite is not null
                    ? Results.Accepted("/api/global/benchmarks", suite)
                    : Results.Problem(problem ?? "Could not start benchmark.", statusCode: StatusCodes.Status409Conflict);
            })
            .WithName("RunGlobalBenchmarks")
            .RequireSameOrigin();

        group.MapDelete("/{id}", (string id, BenchmarkService benchmarks) =>
                benchmarks.DeleteResult(id)
                    ? Results.Ok(benchmarks.GetSuite())
                    : Results.Problem("Benchmark result not found.", statusCode: StatusCodes.Status404NotFound))
            .WithName("DeleteGlobalBenchmark")
            .RequireSameOrigin();

        group.MapDelete("", (BenchmarkService benchmarks) =>
            {
                benchmarks.ClearHistory();
                return Results.Ok(benchmarks.GetSuite());
            })
            .WithName("ClearGlobalBenchmarks")
            .RequireSameOrigin();

        return app;
    }
}

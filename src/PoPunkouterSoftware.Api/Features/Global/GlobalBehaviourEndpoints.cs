using FluentValidation;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// The R1 behaviour workshop (docs/prd.md Epics B–F, SPEC.md §4): <c>/api/global/behaviours</c>, owner-only like
/// the rest of <c>/api/global</c>.
/// </summary>
/// <remarks>
/// The first read seeds the table from the crawl's R1 skills backlog (owner's decision D2: the table then becomes
/// the source of truth). When the table cannot be reached the same seed is returned with <c>saved: false</c>, so
/// the page still shows the behaviours, read-only.
/// </remarks>
internal static class GlobalBehaviourEndpoints
{
    internal static WebApplication MapGlobalBehaviourEndpoints(this WebApplication app)
    {
        var behaviours = app.MapGroup("/api/global/behaviours").WithTags("Global").RequireAuthorization();

        behaviours.MapGet("/", async (GlobalDataStore data, UniteBehaviourStore store, TimeProvider clock, CancellationToken ct) =>
            {
                var crawl = data.LoadBrains();
                var records = await store.ListAsync(ct);
                var saved = records is not null;
                if (records is { Count: 0 })
                {
                    var seed = UniteBehaviourCatalog.Seed(crawl.Skills, clock.GetUtcNow());
                    saved = await store.AddMissingAsync(seed, ct);
                    records = saved ? await store.ListAsync(ct) ?? seed : seed;
                }

                records ??= UniteBehaviourCatalog.Seed(crawl.Skills, clock.GetUtcNow());
                return Results.Ok(new UniteBehaviourListDto
                {
                    Behaviours = UniteBehaviourCatalog.Project(records, crawl.Skills),
                    Saved = saved,
                    Crawled = crawl.Generated,
                });
            })
            .WithName("GetGlobalBehaviours");

        behaviours.MapPost("/", async (UniteBehaviourEditRequest request, IValidator<UniteBehaviourEditRequest> validator,
                GlobalDataStore data, UniteBehaviourStore store, TimeProvider clock, CancellationToken ct) =>
            {
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());

                var record = UniteBehaviourCatalog.Create(request, clock.GetUtcNow());
                return await store.AddAsync(record, ct) switch
                {
                    UniteBehaviourWrite.Ok => Results.Created($"/api/global/behaviours/{record.Id}", Project(record, data)),
                    UniteBehaviourWrite.Conflict => Results.Problem($"A behaviour with the id '{record.Id}' already exists.", statusCode: StatusCodes.Status409Conflict),
                    _ => Unavailable(),
                };
            })
            .WithName("CreateGlobalBehaviour")
            .ProducesValidationProblem();

        behaviours.MapPut("/{id}", async (string id, UniteBehaviourEditRequest request, IValidator<UniteBehaviourEditRequest> validator,
                GlobalDataStore data, UniteBehaviourStore store, TimeProvider clock, CancellationToken ct) =>
            {
                // The route names the behaviour; an id in the body cannot redirect the edit to another one.
                request.Id = id;
                var validation = await validator.ValidateAsync(request, ct);
                if (!validation.IsValid)
                    return Results.ValidationProblem(validation.ToDictionary());

                var (found, current, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (current is null)
                    return Unavailable();

                var (edited, problem) = UniteBehaviourCatalog.Edit(current, request, clock.GetUtcNow());
                if (edited is null)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);

                return await store.ReplaceAsync(edited, etag, ct) switch
                {
                    UniteBehaviourWrite.Ok => Results.Ok(Project(edited, data)),
                    UniteBehaviourWrite.Conflict => Results.Problem($"{current.Title} changed while you were editing it. Reload and try again.", statusCode: StatusCodes.Status409Conflict),
                    UniteBehaviourWrite.Missing => Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound),
                    _ => Unavailable(),
                };
            })
            .WithName("UpdateGlobalBehaviour")
            .ProducesValidationProblem();

        // ── Training (slice 3): one session per run of the trainer; running sessions are re-checked on every read ──

        behaviours.MapGet("/{id}", async (string id, GlobalDataStore data, UniteBehaviourStore store,
                GcpTrainingService cloud, BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct) =>
            {
                var (found, record, _) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();

                var sessions = await RefreshAsync(await store.ListSessionsAsync(id, ct) ?? [], store, cloud, laptop, clock, ct);
                var newest = sessions.MaxBy(s => s.StartedAt);
                var resume = newest is null ? null : BehaviourTrainingPlan.ContinueSource(sessions, newest.Target);
                return Results.Ok(new UniteBehaviourDetailDto
                {
                    Behaviour = Project(record, data),
                    Sessions = [.. sessions.OrderByDescending(s => s.StartedAt).Select(s => s.ToDto())],
                    LaptopAvailable = laptop.IsAvailable,
                    CloudMode = cloud.Mode,
                    StartProblem = BehaviourTrainingPlan.StartProblem(record, sessions, new BehaviourTrainRequest()),
                    ContinueRunId = resume?.RunId,
                });
            })
            .WithName("GetGlobalBehaviour");

        behaviours.MapPost("/{id}/train", async (string id, BehaviourTrainRequest request, UniteBehaviourStore store,
                GcpTrainingService cloud, BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct) =>
            {
                var (found, record, etag) = await store.GetAsync(id, ct);
                if (found == UniteBehaviourWrite.Missing)
                    return Results.Problem($"There is no behaviour '{id}'.", statusCode: StatusCodes.Status404NotFound);
                if (record is null)
                    return Unavailable();
                var stored = await store.ListSessionsAsync(id, ct);
                if (stored is null)
                    return Unavailable();

                var sessions = await RefreshAsync(stored, store, cloud, laptop, clock, ct);
                if (BehaviourTrainingPlan.StartProblem(record, sessions, request) is { } problem)
                    return Results.Problem(problem, statusCode: StatusCodes.Status409Conflict);

                var from = request.Continue ? BehaviourTrainingPlan.ContinueSource(sessions, request.Target) : null;
                var now = clock.GetUtcNow();
                TrainActionResponse launched;
                string? checkpoint = null;
                if (request.Target == TrainingTargets.Cloud)
                {
                    var job = BehaviourTrainingPlan.CloudJob(record, from?.Checkpoint, request.Hours);
                    launched = await cloud.LaunchBehaviourAsync(job, request.Dry, ct);
                    if (launched is { Ok: true, RunId: { } run })
                        checkpoint = BehaviourTrainingPlan.CloudCheckpoint(cloud.BucketRoot, run);
                }
                else
                {
                    launched = laptop.Start(record, BehaviourTrainingPlan.RunId(record.Id, now), from, request.Dry);
                    if (launched is { Ok: true, RunId: { } run })
                        checkpoint = $"{BehaviourTrainingPlan.LaptopRunFolder(run)}/checkpoint.pt";
                }

                if (request.Dry || !launched.Ok || launched.RunId is null || checkpoint is null)
                    return Results.Ok(launched);

                var saved = await store.SaveSessionAsync(new UniteBehaviourSession
                {
                    BehaviourId = record.Id,
                    RunId = launched.RunId,
                    Target = request.Target,
                    StartedAt = now,
                    ContinuedFrom = from?.RunId,
                    Checkpoint = checkpoint,
                }, ct);
                if (saved != UniteBehaviourWrite.Ok)
                    launched.Output += "\nWARNING: the run started but its session could not be recorded; check the table before starting another.";

                // PRD C1: starting moves a Not trained behaviour to In progress. The ETag keeps an edit made meanwhile.
                if (record.Status == BehaviourStatuses.NotTrained)
                    await store.ReplaceAsync(record with { Status = BehaviourStatuses.InProgress, UpdatedAt = now }, etag, ct);

                return Results.Ok(launched);
            })
            .WithName("TrainGlobalBehaviour");

        behaviours.MapPost("/{id}/stop", async (string id, UniteBehaviourStore store, GcpTrainingService cloud,
                BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct) =>
            {
                var stored = await store.ListSessionsAsync(id, ct);
                if (stored is null)
                    return Unavailable();

                var sessions = await RefreshAsync(stored, store, cloud, laptop, clock, ct);
                if (sessions.FirstOrDefault(s => s.State == SessionStates.Running) is not { } running)
                    return Results.Problem("Nothing is training for this behaviour.", statusCode: StatusCodes.Status409Conflict);

                return Results.Ok(running.Target == TrainingTargets.Cloud
                    ? await cloud.RequestStopAsync(running.RunId, ct)
                    : laptop.RequestStop(running.RunId));
            })
            .WithName("StopGlobalBehaviour");

        return app;
    }

    /// <summary>
    /// Re-checks every running session (bucket and VM list, or the laptop run folder) and saves the ones that moved.
    /// A probe that cannot answer (GCP unconfigured, the laptop's run seen from Azure) leaves the session as it was.
    /// </summary>
    private static async Task<List<UniteBehaviourSession>> RefreshAsync(List<UniteBehaviourSession> sessions,
        UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop, TimeProvider clock, CancellationToken ct)
    {
        var result = new List<UniteBehaviourSession>(sessions.Count);
        foreach (var session in sessions)
        {
            if (session.State != SessionStates.Running)
            {
                result.Add(session);
                continue;
            }

            var probe = session.Target == TrainingTargets.Cloud
                ? await cloud.ProbeRunAsync(session.RunId, ct)
                : laptop.Probe(session);
            if (probe is null || (probe.State == session.State && probe.HasCheckpoint == session.HasCheckpoint))
            {
                result.Add(session);
                continue;
            }

            var moved = session with
            {
                State = probe.State,
                HasCheckpoint = probe.HasCheckpoint,
                Note = probe.Note,
                EndedAt = probe.State == SessionStates.Running ? null : clock.GetUtcNow(),
            };
            await store.SaveSessionAsync(moved, ct);
            result.Add(moved);
        }

        return result;
    }

    private static UniteBehaviourDto Project(UniteBehaviourRecord record, GlobalDataStore data) =>
        UniteBehaviourCatalog.Project([record], data.LoadBrains().Skills).Single();

    private static IResult Unavailable() =>
        Results.Problem("The behaviour table cannot be reached right now, so nothing was saved. Try again in a minute.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
}

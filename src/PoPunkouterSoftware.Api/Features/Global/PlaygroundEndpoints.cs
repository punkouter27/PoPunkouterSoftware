using System.Text.RegularExpressions;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Endpoints for THE PLAYGROUND (<c>/playground</c>): serves the standalone extra copy of
/// finished UNITE models and brains (<see cref="PlaygroundStore"/>: blob in Azure, disk otherwise). Owner-authorized.
/// </summary>
internal static partial class PlaygroundEndpoints
{
    [GeneratedRegex(@"^(?:scene\.xml|creature\.xml|contract\.json|skin\.glb|thumb\.(?:gif|webp)|[a-z0-9_]{1,64}\.gen\.js|meshes/[A-Za-z0-9_.-]{1,128}\.(?:obj|stl|STL|png))$")]
    internal static partial Regex PlaygroundModelFile();

    internal static WebApplication MapPlaygroundEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/global/playground").WithTags("Global").RequireAuthorization();

        group.MapGet("", async (PlaygroundStore store, CancellationToken ct) =>
                Results.Ok(await store.GetManifestAsync(ct)))
            .WithName("GetPlaygroundManifest");

        group.MapPost("/sync", async (PlaygroundStore store, CancellationToken ct) =>
                Results.Ok(await store.SyncAllAsync(ct)))
            .WithName("SyncPlaygroundCopies")
            .RequireSameOrigin();

        group.MapDelete("", async (PlaygroundStore store, UniteHistoryService history, CancellationToken ct) =>
            {
                var result = await store.ClearAllAsync(ct);
                if (result.Ok)
                    await history.RecordAsync(HistoryKinds.Delete, "playground:all", "Deleted all models and behaviors from The Playground", ct);
                return Results.Ok(result);
            })
            .WithName("ClearPlayground")
            .RequireSameOrigin();

        group.MapPost("/export/{name}", async (string name, PlaygroundStore store, UniteHistoryService history, CancellationToken ct) =>
            {
                var result = await store.ExportBrainAsync(name, ct);
                if (result.Ok)
                    await history.RecordAsync(HistoryKinds.Export, $"playground:{name}", $"Sent {name} to The Playground", ct,
                        details: [$"Brain: {name}"]);
                return result.Ok ? Results.Ok(result) : Results.Problem(result.Message, statusCode: StatusCodes.Status409Conflict);
            })
            .WithName("ExportBrainToPlayground")
            .RequireSameOrigin();

        group.MapPost("/stage-behaviours", async (PlaygroundStageBehavioursRequest request, PlaygroundStore playground,
                UniteBehaviourStore behaviours, GlobalDataStore data, BehaviourLaptopTrainer laptop, GcpTrainingService cloud,
                UniteRunArchive runArchive, UniteBrainStore brainStore, UniteCloudCreatures cloudModels, TimeProvider clock,
                IWebHostEnvironment env, CancellationToken ct) =>
            {
                var allRecords = await behaviours.ListAsync(ct);
                if (allRecords is null)
                    return Results.Problem("The behaviour table cannot be reached right now.", statusCode: StatusCodes.Status503ServiceUnavailable);

                var wantedIds = (request.BehaviourIds ?? [])
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                List<UniteBehaviourRecord> targets;
                if (wantedIds.Count > 0)
                {
                    var byId = allRecords.Where(r => !r.Retired).ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
                    targets = wantedIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
                }
                else if (!string.IsNullOrWhiteSpace(request.Creature))
                {
                    var cid = UniteCreatures.OrDefault(request.Creature.Trim());
                    targets = allRecords
                        .Where(r => !r.Retired && string.Equals(UniteCreatures.OrDefault(r.Creature), cid, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                else
                {
                    return Results.BadRequest(new { error = "Provide behaviourIds or creature." });
                }

                var manifest = await playground.GetManifestAsync(ct);
                var existingBrains = manifest.Brains.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
                var storeBrains = data.LoadBrains().Brains;
                var stagedNames = new List<string>();
                var missing = new List<string>();

                foreach (var rec in targets)
                {
                    var creature = UniteCreatures.OrDefault(rec.Creature);
                    // 1. Prefer already-published Complete version if present.
                    if (rec.LatestVersion is { } ver)
                    {
                        var pubName = $"{rec.Id}_v{ver}";
                        if (existingBrains.ContainsKey(pubName))
                        {
                            stagedNames.Add(pubName);
                            continue;
                        }
                        if (storeBrains.Any(b => string.Equals(b.Name, pubName, StringComparison.OrdinalIgnoreCase)))
                        {
                            var exp = await playground.ExportBrainAsync(pubName, ct);
                            if (exp.Ok)
                            {
                                stagedNames.Add(pubName);
                                continue;
                            }
                        }
                    }

                    if (!request.IncludeCandidates)
                    {
                        missing.Add(rec.Title);
                        continue;
                    }

                    // 2. Refresh & ingest any freshly finished runs before looking up candidates.
                    var sessions = await GlobalBehaviourEndpoints.RefreshAsync(
                        await behaviours.ListSessionsAsync(rec.Id, ct) ?? [], behaviours, cloud, laptop, clock, ct);
                    var candidates = await GlobalBehaviourEndpoints.IngestAsync(
                        rec, sessions, await behaviours.ListCandidatesAsync(rec.Id, ct) ?? [],
                        behaviours, cloud, laptop, clock, env, ct, cloudModels);
                    var best = candidates
                        .Where(c => c.MeetsContract)
                        .OrderByDescending(c => c.Corners.Count(kv => kv.Value))
                        .ThenByDescending(c => c.ProducedAt)
                        .FirstOrDefault();
                    if (best is null)
                    {
                        missing.Add(rec.Title);
                        continue;
                    }

                    var (onnx, sidecar) = await ReadCandidateFilesAsync(best, creature, laptop, cloud, runArchive, brainStore, ct);
                    if (onnx is null || sidecar is null)
                    {
                        missing.Add(rec.Title);
                        continue;
                    }

                    var candBrainName = $"{rec.Id}_cand";
                    var runSession = sessions.FirstOrDefault(s => string.Equals(s.RunId, best.RunId, StringComparison.OrdinalIgnoreCase));
                    var durationSec = await UniteInventoryService.ResolveTrainingDurationSecondsAsync(runSession, laptop, cloud, ct);
                    var staged = await playground.StageCandidateBrainAsync(
                        candBrainName, creature, rec.Skill, rec.Title, best.PolicySha256,
                        onnx, sidecar, best.Corners.Count(kv => kv.Value), best.Corners.Count, durationSec, ct);
                    if (staged.Ok)
                        stagedNames.Add(candBrainName);
                    else
                        missing.Add(rec.Title);
                }

                var url = stagedNames.Count > 0
                    ? $"/playground?brains={Uri.EscapeDataString(string.Join(",", stagedNames))}"
                    : "/playground";
                var msg = stagedNames.Count > 0
                    ? $"Ready to compare {stagedNames.Count} passing brain{(stagedNames.Count == 1 ? "" : "s")} in The Playground" +
                      (missing.Count > 0 ? $" ({missing.Count} still training or not passing yet)." : ".")
                    : "None of these behaviors have passed their checks yet. They become viewable in The Playground once they succeed at their behavior.";
                return Results.Ok(new PlaygroundStageBehavioursResponse
                {
                    Ok = stagedNames.Count > 0,
                    Message = msg,
                    BrainNames = stagedNames,
                    MissingBehaviours = missing,
                    PlaygroundUrl = url,
                });
            })
            .WithName("StageBehavioursToPlayground")
            .RequireSameOrigin();

        group.MapDelete("/brains/{name}", async (string name, PlaygroundStore store, UniteHistoryService history, CancellationToken ct) =>
            {
                var result = await store.RemoveBrainAsync(name, ct);
                if (result.Ok)
                    await history.RecordAsync(HistoryKinds.Delete, $"playground:{name}", $"Removed {name} from The Playground", ct,
                        details: [$"Brain: {name}"]);
                return result.Ok ? Results.Ok(result) : Results.Problem(result.Message, statusCode: StatusCodes.Status409Conflict);
            })
            .WithName("RemoveBrainFromPlayground")
            .RequireSameOrigin();

        group.MapGet("/models/{id}/{**path}", async (string id, string path, PlaygroundStore store, HttpContext http, CancellationToken ct) =>
            {
                if (!PlaygroundModelFile().IsMatch(path) || await store.ReadModelFileAsync(id, path, ct) is not { } bytes)
                    return Results.NotFound();

                http.Response.Headers.CacheControl = GlobalUniteGalleryEndpoints.ShortCache;
                return Results.Bytes(bytes, GlobalUniteGalleryEndpoints.ContentType(path));
            })
            .WithName("GetPlaygroundModelFile");

        group.MapGet("/brains/{name}/{kind}", async (string name, string kind, PlaygroundStore store, HttpContext http, CancellationToken ct) =>
            {
                if (kind is not ("onnx" or "sidecar") || await store.ReadBrainFileAsync(name, kind, ct) is not { } bytes)
                    return Results.NotFound();

                http.Response.Headers.CacheControl = GlobalUniteGalleryEndpoints.ShortCache;
                return Results.Bytes(bytes, kind == "onnx" ? "application/octet-stream" : "application/json");
            })
            .WithName("GetPlaygroundBrainFile");

        // Deterministic PCG arena generator (mirrors unite/tools/unite_pcg.py) for live Playground & UE5 PCG export.
        group.MapGet("/pcg", (string? preset, int? seed, int? n, double? halfSize) =>
            {
                var p = (preset ?? "rocky").Trim().ToLowerInvariant();
                if (!PcgPresetConfigs.TryGetValue(p, out var cfg))
                    return Results.BadRequest(new { error = "preset must be rocky, stairs, curbs, court, track, or soft_mat" });
                var gridN = Math.Clamp(n ?? 65, 17, 129);
                var half = Math.Clamp(halfSize ?? 5.5, 2.0, 20.0);
                var s = seed ?? 20261204;
                var cell = (2.0 * half) / (gridN - 1);
                var rng = new Random(s);
                var phases = Enumerable.Range(0, 4)
                    .Select(_ => (fx: 0.3 + rng.NextDouble() * 1.1, fy: 0.3 + rng.NextDouble() * 1.1, ph: rng.NextDouble() * Math.Tau))
                    .ToArray();
                var heights = new float[gridN * gridN];
                for (var r = 0; r < gridN; r++)
                {
                    var y = r * cell - half;
                    for (var c = 0; c < gridN; c++)
                    {
                        var x = c * cell - half;
                        double v = p switch
                        {
                            "stairs" => Math.Max(Math.Abs(x), Math.Abs(y)) < 0.8 ? 0.0 : Math.Min(1.0, Math.Floor((Math.Max(Math.Abs(x), Math.Abs(y)) - 0.8) / 0.45) * 0.34),
                            "curbs" => (Math.Abs(x) % 2.2) is >= 0.9 and <= 1.35 ? 0.85 : 0.0,
                            "court" or "track" => 0.05 + 0.05 * Math.Sin(r * 0.15) * Math.Cos(c * 0.15),
                            "soft_mat" => 0.2 + 0.12 * Math.Sin(r * 0.25) * Math.Sin(c * 0.25),
                            _ => ComputeRocky(x, y, phases, rng),
                        };
                        heights[r * gridN + c] = (float)Math.Clamp(v, 0.0, 1.0);
                    }
                }
                return Results.Ok(new
                {
                    preset = p,
                    seed = s,
                    n = gridN,
                    halfSizeM = half,
                    topM = cfg.TopM,
                    friction = cfg.Friction,
                    solref = cfg.Solref,
                    ueLightingProfile = cfg.Lighting,
                    rgba = cfg.Rgba,
                    description = cfg.Description,
                    heights,
                    uePcgArena = new { version = 1, preset = p, seed = s, gridSize = gridN, halfSizeM = half, topM = cfg.TopM, friction = cfg.Friction, lightingProfile = cfg.Lighting },
                });
            })
            .WithName("GetPlaygroundPcgArena");

        return app;
    }

    private sealed record PcgConfig(double TopM, double Friction, double[] Solref, string Lighting, double[] Rgba, string Description);

    private static readonly Dictionary<string, PcgConfig> PcgPresetConfigs = new(StringComparer.Ordinal)
    {
        ["stairs"] = new(0.18, 0.95, [0.02, 1.0], "lab_neutral", [0.50, 0.52, 0.56, 1.0], "Concentric stepped stairs & curbs"),
        ["curbs"] = new(0.08, 0.9, [0.02, 1.0], "lab_neutral", [0.48, 0.49, 0.51, 1.0], "Urban curb ledges and tactile strips"),
        ["court"] = new(0.01, 1.15, [0.018, 1.0], "court_megalights", [0.72, 0.56, 0.36, 1.0], "Hardwood basketball court"),
        ["track"] = new(0.02, 1.05, [0.02, 1.0], "track_stadium", [0.66, 0.27, 0.22, 1.0], "High-grip oval athletics track"),
        ["soft_mat"] = new(0.015, 0.82, [0.048, 0.72], "lab_neutral", [0.24, 0.42, 0.62, 1.0], "Compliant deformable gym mat"),
        ["rocky"] = new(0.03, 0.9, [0.02, 1.0], "outdoor_overcast", [0.45, 0.42, 0.38, 1.0], "Natural rocky/lumpy R37 heightfield"),
    };

    private static double ComputeRocky(double x, double y, (double fx, double fy, double ph)[] phases, Random rng)
    {
        var val = 0.5;
        for (var i = 0; i < phases.Length; i++)
            val += (0.25 / (i + 1)) * Math.Sin(x * phases[i].fx + phases[i].ph) * Math.Cos(y * phases[i].fy - phases[i].ph);
        return val + (rng.NextDouble() * 0.08 - 0.04);
    }

    private static async Task<(byte[]? Onnx, byte[]? Sidecar)> ReadCandidateFilesAsync(
        BehaviourCandidateDto candidate,
        string creature,
        BehaviourLaptopTrainer laptop,
        GcpTrainingService cloud,
        UniteRunArchive runArchive,
        UniteBrainStore brains,
        CancellationToken ct)
    {
        async Task<byte[]?> ReadOneAsync(string file)
        {
            var bytes = candidate.Target == TrainingTargets.Cloud
                ? await cloud.ReadRunBytesAsync(candidate.RunId, file, ct)
                : await laptop.ReadRunBytesAsync(candidate.RunId, file, ct);
            if (bytes is null && runArchive.IsEnabled && BehaviourRunAdoption.IsRunId(candidate.RunId))
            {
                try { bytes = await runArchive.ReadAsync(candidate.RunId, file, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { bytes = null; }
            }
            if (bytes is null && !string.IsNullOrWhiteSpace(candidate.PolicySha256))
            {
                try { bytes = await brains.GetAsync($"{creature}/{candidate.PolicySha256}/{file}", ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { bytes = null; }
            }
            return bytes;
        }

        var onnx = await ReadOneAsync("policy.onnx");
        var sidecar = await ReadOneAsync("policy.json");
        if (onnx is null || sidecar is null)
            return (null, null);
        if (!string.IsNullOrWhiteSpace(candidate.PolicySha256) && !UniteBrainStore.HashMatches(onnx, candidate.PolicySha256))
            return (null, null);
        return (onnx, sidecar);
    }
}

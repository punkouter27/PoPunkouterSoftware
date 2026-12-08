using System.Text.Json;
using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Delete behaviour, Delete model and Delete ALL training and models (owner, 2026-12-08). One place for the rules:
/// <list type="bullet">
/// <item>Nothing is deleted while any affected run is training (the trainer would keep writing): stop it on Step 3 first.</item>
/// <item>A behaviour goes with everything it owns: its table rows (runs, candidates, versions) and each run's files
/// (the laptop folder, the cloud bucket folder, a copy pulled to this PC). Files go first, rows last, so a delete that
/// fails half-way can simply be pressed again.</item>
/// <item>Published brains stay: the brain store and <c>docs/unite/brains.json</c> are what the other apps load.</item>
/// <item>A model is files in this repo, so it is deleted on the PC only (<c>scripts/global/remove_model.py</c>), never the
/// Unitree R1. Its behaviours go with it.</item>
/// </list>
/// </summary>
public sealed class TrainingWiper(UniteBehaviourStore store, GcpTrainingService cloud, BehaviourLaptopTrainer laptop,
    LocalTrainingService local, TimeProvider clock, ILogger<TrainingWiper> logger)
{
    /// <summary>An outcome the endpoint turns into a response: a result (200), or a status code and the reason.</summary>
    public sealed record Outcome(TrainingDeleteResultDto? Result, int Status, string? Problem)
    {
        public static Outcome Done(TrainingDeleteResultDto result) => new(result, StatusCodes.Status200OK, null);
        public static Outcome Refused(int status, string problem) => new(null, status, problem);
    }

    private static Outcome TableUnavailable() => Outcome.Refused(StatusCodes.Status503ServiceUnavailable,
        "The behaviour table cannot be reached right now, so nothing was deleted. Try again in a minute.");

    /// <summary>Null when models can be deleted here, else why not (plain words for the page).</summary>
    public string? ModelDeleteUnavailable =>
        laptop.IsAvailable && local.RepoRoot is { } root && File.Exists(RemoverScript(root))
            ? null
            : "Models are files in the repo on your PC: open http://localhost:8000 there to delete one.";

    private static string RemoverScript(string repoRoot) => Path.Combine(repoRoot, "scripts", "global", "remove_model.py");

    /// <summary>Delete behaviour: the behaviour, its runs and their files.</summary>
    public async Task<Outcome> DeleteBehaviourAsync(string id, CancellationToken ct)
    {
        var (found, record, _) = await store.GetAsync(id, ct);
        if (found == UniteBehaviourWrite.Missing)
            return Outcome.Refused(StatusCodes.Status404NotFound, $"There is no behaviour '{id}'.");
        if (record is null)
            return TableUnavailable();

        var result = new TrainingDeleteResultDto();
        return await DeleteBehavioursAsync([record], result, deleteRows: true, ct) ?? Outcome.Done(result);
    }

    /// <summary>Delete model: every behaviour of the model (as Delete behaviour), then its files. Never the R1.</summary>
    public async Task<Outcome> DeleteModelAsync(string id, CancellationToken ct)
    {
        if (!BehaviourIds.IsValid(id))
            return Outcome.Refused(StatusCodes.Status400BadRequest, $"'{id}' is not a model id.");
        if (id == UniteCreatures.R1)
            return Outcome.Refused(StatusCodes.Status409Conflict, "The Unitree R1 is your physical robot twin: it cannot be deleted.");
        if (ModelDeleteUnavailable is { } why)
            return Outcome.Refused(StatusCodes.Status409Conflict, why);
        if (!Directory.Exists(UnitePaths.CreatureDir(local.RepoRoot!, id)))
            return Outcome.Refused(StatusCodes.Status404NotFound, $"There is no model '{id}'.");

        if (await store.ListAsync(ct) is not { } records)
            return TableUnavailable();

        var result = new TrainingDeleteResultDto();
        var own = records.Where(r => UniteCreatures.OrDefault(r.Creature) == id).ToList();
        if (await DeleteBehavioursAsync(own, result, deleteRows: true, ct) is { } refused)
            return refused;

        await RemoveModelFilesAsync(id, result, ct);
        return Outcome.Done(result);
    }

    /// <summary>
    /// Delete ALL training and models: every behaviour (retired ones and AI-generated skills too), every run's files,
    /// every laptop run folder (adopted or not), and on the PC every model except the R1.
    /// </summary>
    public async Task<Outcome> WipeAllAsync(CancellationToken ct)
    {
        if (await store.ListAsync(ct) is not { } records)
            return TableUnavailable();

        var result = new TrainingDeleteResultDto();
        if (await DeleteBehavioursAsync(records, result, deleteRows: false, ct) is { } refused)
            return refused;

        // Run folders no behaviour lists (never adopted, or left by an older delete) would be adopted back later.
        var (orphans, problems) = laptop.DeleteAllRuns();
        result.Runs += orphans;
        result.Notes.AddRange(problems);
        DeletePulledCloudRuns(result);

        if (await store.DeleteEverythingAsync(ct) is null)
            return TableUnavailable();
        result.Behaviours = [.. records.Select(r => r.Title).Order(StringComparer.Ordinal)];

        if (ModelDeleteUnavailable is { } why)
        {
            result.Notes.Add($"Models were kept: {why} Press Delete ALL there to delete them.");
        }
        else
        {
            var creatures = Path.Combine(UnitePaths.UniteDir(local.RepoRoot!), "creatures");
            foreach (var dir in Directory.GetDirectories(creatures).Order(StringComparer.Ordinal))
            {
                var id = Path.GetFileName(dir);
                if (id != UniteCreatures.R1 && BehaviourIds.IsValid(id))
                    await RemoveModelFilesAsync(id, result, ct);
            }
        }

        logger.LogWarning("Delete ALL: {Behaviours} behaviours, {Runs} runs, models {Models}", result.Behaviours.Count, result.Runs,
            string.Join(", ", result.Models));
        return Outcome.Done(result);
    }

    /// <summary>
    /// Refuses (409) when any of <paramref name="records"/> is training; otherwise deletes each run's files, then (when
    /// <paramref name="deleteRows"/>) each behaviour's rows. Null when it went through.
    /// </summary>
    private async Task<Outcome?> DeleteBehavioursAsync(List<UniteBehaviourRecord> records, TrainingDeleteResultDto result,
        bool deleteRows, CancellationToken ct)
    {
        var sessions = new Dictionary<string, List<UniteBehaviourSession>>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (await store.ListSessionsAsync(record.Id, ct) is not { } stored)
                return TableUnavailable();
            sessions[record.Id] = await GlobalBehaviourEndpoints.RefreshAsync(stored, store, cloud, laptop, clock, ct);
        }

        var training = records.Where(r => sessions[r.Id].Any(s => s.State == SessionStates.Running)).ToList();
        if (training.Count == 1 && UniteBehaviourCatalog.DeleteProblem(training[0], training: true) is { } one)
            return Outcome.Refused(StatusCodes.Status409Conflict, one);
        if (training.Count > 1)
            return Outcome.Refused(StatusCodes.Status409Conflict,
                $"{string.Join(", ", training.Select(r => r.Title))} are training now. Stop them on Step 3 first, then delete. Nothing was deleted.");

        foreach (var record in records)
        {
            foreach (var session in sessions[record.Id])
            {
                var note = session.Target == TrainingTargets.Cloud
                    ? await cloud.DeleteRunFilesAsync(session.RunId, ct)
                    : laptop.DeleteRun(session.RunId);
                result.Runs++;
                if (note is not null)
                    result.Notes.Add(note);
            }

            if (!deleteRows)
                continue;
            if (await store.DeleteBehaviourAsync(record.Id, ct) == UniteBehaviourWrite.Unavailable)
                return TableUnavailable();
            result.Behaviours.Add(record.Title);
        }

        return null;
    }

    /// <summary>Delete ALL: every copy <c>gcp_queue.py pull</c> left on this PC (their bucket folders went with their runs).</summary>
    private void DeletePulledCloudRuns(TrainingDeleteResultDto result)
    {
        if (cloud.RepoRoot is not { } repo)
            return;
        var root = Path.Combine(repo, GcpTrainingService.PulledRunsDir);
        if (!Directory.Exists(root))
            return;
        foreach (var dir in Directory.GetDirectories(root))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Notes.Add($"The pulled cloud run {Path.GetFileName(dir)} could not be deleted ({ex.Message}).");
            }
        }
    }

    /// <summary>Runs <c>remove_model.py</c> (it keeps the crawl's JSON style) and records what it removed.</summary>
    private async Task RemoveModelFilesAsync(string id, TrainingDeleteResultDto result, CancellationToken ct)
    {
        var repo = local.RepoRoot!;
        var (ok, output) = await UniteToolRunner.RunAsync(repo, UniteToolRunner.UvArgs(), ["-X", "utf8", RemoverScript(repo), id], logger, ct);
        var line = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(l => l.StartsWith('{'));
        List<string> problems = [];
        if (line is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("problems", out var p) && p.ValueKind == JsonValueKind.Array)
                    problems = [.. p.EnumerateArray().Select(x => x.GetString()).OfType<string>()];
            }
            catch (JsonException)
            {
                // The tool's last line was not its result: treated like any failed run below.
            }
        }

        if (ok && problems.Count == 0)
            result.Models.Add(id);
        else
            result.Notes.Add($"Model {id} was not fully deleted: " + (problems.Count > 0 ? string.Join(" ", problems) : output.Trim()));
    }
}

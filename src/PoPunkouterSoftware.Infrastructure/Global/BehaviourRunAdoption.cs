using System.Text.Json.Nodes;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// One record of training (docs/architecture.md, R1 behaviour workshop): a UNITE run started outside the site (the
/// laptop pipeline <c>scripts/global/unite_pipeline.py</c>, a cloud job from <c>scripts/gcp/gcp_queue.py</c>) gets a
/// session like one started from Step 3, on the behaviour whose creature and skill it trains. No I/O here.
/// </summary>
public static class BehaviourRunAdoption
{
    public const int MaxRunIdLength = 100;

    /// <summary>
    /// A run id that is safe as a folder, bucket and table value: lowercase letters, digits, <c>_</c> and <c>-</c>,
    /// starting with a letter or digit (so never <c>..</c> or a path).
    /// </summary>
    public static bool IsRunId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxRunIdLength && (char.IsAsciiLetterLower(id[0]) || char.IsAsciiDigit(id[0]))
        && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-');

    /// <summary>
    /// The behaviour a run belongs to: the one (not retired) whose creature and skill are the run's. When several match,
    /// one still being trained wins over a Complete one, then the lowest id, so the choice never changes between reads.
    /// </summary>
    public static UniteBehaviourRecord? Match(IEnumerable<UniteBehaviourRecord> records, string? creature, string? skill) =>
        string.IsNullOrEmpty(creature) || string.IsNullOrEmpty(skill)
            ? null
            : records
                .Where(r => !r.Retired && r.Creature == creature && r.Skill == skill)
                .OrderBy(r => r.Status == BehaviourStatuses.Complete ? 1 : 0)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .FirstOrDefault();

    /// <summary>What a brain says it is: from its sidecar (<c>policy.json</c>) or a trainer command line.</summary>
    /// <param name="ContractVersion">The sidecar's <c>contract_version</c>; null for a command line (no brain yet).</param>
    public sealed record RunIdentity(string Creature, string Skill, int? ContractVersion = null);

    /// <summary>
    /// The creature and skill of a UNITE sidecar, or null when it is not one (no creature, skill or contract_version:
    /// a legacy or foreign brain).
    /// </summary>
    public static RunIdentity? ReadSidecar(string? json)
    {
        JsonNode? node;
        try
        {
            node = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        var creature = Text(node?["creature"]);
        var skill = Text(node?["skill"]);
        var contract = node?["contract_version"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : (int?)null;
        return creature is null || skill is null || contract is null || !BehaviourIds.IsValid(creature) || !BehaviourIds.IsValid(skill)
            ? null
            : new RunIdentity(creature, skill, contract);
    }

    /// <summary>The pipeline's <c>status.json</c> (<c>scripts/global/.local/unite_pipeline/&lt;run&gt;/</c>): creature, skill and state.</summary>
    public static (RunIdentity? Identity, string? State, DateTimeOffset? Started) ReadPipelineStatus(string? json)
    {
        JsonNode? node;
        try
        {
            node = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, null, null);
        }

        var creature = Text(node?["creature"]);
        var skill = Text(node?["skill"]);
        var started = DateTimeOffset.TryParse(Text(node?["started"]), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var s) ? s : (DateTimeOffset?)null;
        var identity = creature is not null && skill is not null && BehaviourIds.IsValid(creature) && BehaviourIds.IsValid(skill)
            ? new RunIdentity(creature, skill)
            : null;
        return (identity, Text(node?["state"]), started);
    }

    /// <summary>
    /// The <c>--iters</c> of a pipeline run's current (or last) chunk, from its <c>status.json</c>: each chunk is its own
    /// unite_train.py call whose train_log counts from 1, so Step 4's percent is of the chunk. Null when unknown.
    /// </summary>
    public static int? PipelineChunkIterations(string? json)
    {
        JsonNode? node;
        try
        {
            node = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
        var done = Int(node?["iter"]) ?? 0;
        if (Int(node?["target"]) is { } target && target > done)
            return target - done;
        var chunks = (node?["chunks"] as JsonArray ?? []).Select(c => Int(c?["iter"])).OfType<int>().ToList();
        return chunks.Count switch
        {
            0 => null,
            1 => chunks[0] > 0 ? chunks[0] : null,
            _ => chunks[^1] - chunks[^2] is > 0 and var n ? n : null,
        };
    }

    /// <summary>
    /// When a laptop run really started (owner, 2026-12-03: adopted runs showed the adoption time): the pipeline's
    /// recorded start, else the time Step 3 wrote launch.txt, else the earliest of the folder's creation, its oldest file
    /// and the log's last write minus its last <c>wall_s</c> (the trainer's own clock since it started).
    /// </summary>
    public static DateTimeOffset? LaptopStart(DateTimeOffset? pipelineStarted, DateTimeOffset? launchWritten, DateTimeOffset? folderCreated,
        DateTimeOffset? oldestFile, DateTimeOffset? logWritten, string? log)
    {
        if (pipelineStarted is not null)
            return pipelineStarted;
        if (launchWritten is not null)
            return launchWritten;
        DateTimeOffset? fromLog = logWritten is { } at && BehaviourProgress.ReadLog(log) is { } read
            && read.Last.TryGetValue("wall_s", out var wall) && wall > 0 && double.IsFinite(wall)
            ? at.AddSeconds(-wall)
            : null;
        return new[] { folderCreated, oldestFile, fromLog }.OfType<DateTimeOffset>().Select(t => (DateTimeOffset?)t).Min();
    }

    /// <summary>An adopted session's start differs from the real one by more than this: adopt moves it (clock skew and
    /// the seconds between Step 3 recording a session and writing launch.txt stay inside).</summary>
    public static readonly TimeSpan StartTolerance = TimeSpan.FromMinutes(2);

    /// <summary>
    /// "Train until it passes" in plain words (owner, 2026-12-05), from a pipeline run's <c>status.json</c>: which round it is
    /// on, the best result so far, and, once it ended, why. Null when the text is not a pipeline status.
    /// </summary>
    public static string? PipelineProgress(string? json)
    {
        JsonNode? node;
        try
        {
            node = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        if (node is not JsonObject || Text(node["state"]) is not { } state)
            return null;
        static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
        var chunks = (node["chunks"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var bestIter = Int(node["best"]?["iter"]);
        var bestAt = chunks.FindIndex(c => Int(c["iter"]) == bestIter);
        string Score(JsonObject c) =>
            Int(c["score"]?[0]) is { } passed ? $"{passed}/{passed + ((c["failed"] as JsonArray)?.Count ?? 0)} test conditions" : "no result";
        var best = bestAt >= 0 ? $"{Score(chunks[bestAt])} (round {bestAt + 1})" : null;
        var rounds = chunks.Count;
        var patience = Int(node["patience"]);
        var upTo = Int(node["max_iters"]) is { } max && Int(node["first_iters"]) is { } first && Int(node["chunk_iters"]) is { } step && step > 0
            ? 1 + (int)Math.Ceiling(Math.Max(0, max - first) / (double)step)
            : (int?)null;

        return state switch
        {
            "portable" => $"Passed in round {rounds}: {(chunks.Count > 0 ? Score(chunks[^1]) : "all test conditions")}.",
            "plateau" => $"Stopped after {rounds} rounds: the last {patience ?? 3} brought no improvement. The best round is the result{(best is null ? "" : $": {best}")}.",
            "budget" => $"Stopped at the training limit after {rounds} rounds without passing. The best round is the result{(best is null ? "" : $": {best}")}.",
            "stopped" => $"Stopped on request after {rounds} round(s){(best is null ? "" : $"; best {best}")}.",
            "failed" => $"The trainer failed in round {rounds + 1}: see the pipeline's train.log.",
            _ => $"Train until it passes: round {rounds + 1}{(upTo is { } n ? $" of up to {n}" : "")}"
                 + (best is null ? ", training." : $", training. Best so far: {best}.")
                 + $" It stops as soon as the brain passes, or after {patience ?? 3} rounds in a row without improvement.",
        };
    }

    /// <summary>Pipeline states (unite_pipeline.py) that end a run with a brain: its verdict.</summary>
    public static bool IsPipelineVerdict(string? state) => state is "portable" or "plateau" or "budget";

    /// <summary>
    /// The creature, skill and <c>--out</c> of one <c>unite_train.py</c> invocation in a shell command (a cloud job's
    /// COMMAND, a laptop run's launch.txt); null when the command runs another trainer, runs it more than once (one
    /// brain per run), or loops over outputs (<c>seed$s</c>).
    /// </summary>
    public static (RunIdentity Identity, string? Out)? ParseTrainerCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        var words = command.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('\'', '"'))
            .ToList();
        if (words.Count(w => w.EndsWith("unite_train.py", StringComparison.Ordinal)) != 1)
            return null;

        string? Arg(string flag) => words.IndexOf(flag) is var i and >= 0 && i + 1 < words.Count ? words[i + 1] : null;
        var creature = Arg("--creature");
        var skill = Arg("--skill");
        var output = Arg("--out");
        if (creature is null || skill is null || !BehaviourIds.IsValid(creature) || !BehaviourIds.IsValid(skill)
            || (output is not null && output.Contains('$', StringComparison.Ordinal)))
            return null;
        return (new RunIdentity(creature, skill), output);
    }

    /// <summary>
    /// The folder under <c>cloud_runs/&lt;run&gt;/</c> a cloud job's <c>--out</c> names (catalog jobs write
    /// <c>../cloud_runs/{run_id}/walk</c>); "" when it is the run folder itself (the site's own jobs), null when the
    /// output is somewhere else.
    /// </summary>
    public static string? CloudSubfolder(string runId, string? output)
    {
        if (output is null)
            return null;
        var marker = $"cloud_runs/{runId}";
        var at = output.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return null;
        var rest = output[(at + marker.Length)..].Trim('/');
        return rest.Length == 0 ? "" : IsRunId(rest) ? rest : null;
    }

    /// <summary>
    /// Reads <c>KEY='value'</c> lines (gcp_queue.py's job.env; single quotes, <c>'\''</c> for a quote inside).
    /// </summary>
    public static Dictionary<string, string> ReadJobEnv(string? text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in (text ?? "").Split('\n'))
        {
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
                continue;
            var raw = line[(eq + 1)..].TrimEnd('\r');
            if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
                raw = raw[1..^1].Replace("'\\''", "'", StringComparison.Ordinal);
            values[line[..eq].Trim()] = raw;
        }

        return values;
    }

    /// <summary>A laptop run's checkpoint, relative to the repo (as Step 3 records it).</summary>
    public static string LaptopCheckpoint(string runId) => $"{BehaviourTrainingPlan.LaptopRunFolder(runId)}/checkpoint.pt";

    /// <summary>A cloud run's checkpoint in the bucket, in its sub-folder when the job wrote one.</summary>
    public static string CloudCheckpoint(string bucketRoot, string runId, string? subfolder) =>
        string.IsNullOrEmpty(subfolder)
            ? BehaviourTrainingPlan.CloudCheckpoint(bucketRoot, runId)
            : $"{bucketRoot.TrimEnd('/')}/jobs/{runId}/{BehaviourTrainingPlan.CloudRunsDir}/{runId}/{subfolder}/checkpoint.pt";

    /// <summary>The files a trainer writes into its run folder (logs such as walk.log sit beside it, not in it).</summary>
    private static readonly string[] RunFiles = ["/train_log.csv", "/checkpoint.pt", "/policy.json", "/policy.training.json", "/stopped.json"];

    /// <summary>
    /// The run folder a one-level bucket listing of <paramref name="root"/> (<c>jobs/&lt;run&gt;/unite/cloud_runs/&lt;run&gt;</c>)
    /// shows: root itself when the trainer's files are there (the site's own jobs), else its first sub-folder (catalog
    /// jobs write one, with their log beside it); null when nothing is there yet.
    /// </summary>
    public static string? RunDirFromListing(string root, JsonNode? listing)
    {
        var names = (listing?["items"] as JsonArray ?? [])
            .Select(i => i?["name"] is JsonValue v && v.TryGetValue<string>(out var n) ? n : null);
        if (names.Any(n => n is not null && RunFiles.Any(f => n.EndsWith(f, StringComparison.Ordinal))))
            return root;
        return (listing?["prefixes"] as JsonArray ?? [])
            .Select(p => p is JsonValue v && v.TryGetValue<string>(out var s) ? s.TrimEnd('/') : null)
            .Where(p => p is not null && p.StartsWith(root + "/", StringComparison.Ordinal) && IsRunId(p[(root.Length + 1)..]))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>Parsed metadata and live/final status of a headless Google Colab GPU run (<c>colab_meta.json</c> + <c>colab_status.json</c>).</summary>
    public sealed record ColabRunInfo(
        RunIdentity Identity,
        string? Subfolder,
        DateTimeOffset? Started,
        int? Planned,
        string State,
        string? Note,
        DateTimeOffset? Ended);

    /// <summary>
    /// Reads a headless Google Colab GPU run from <c>unite/cloud_runs/&lt;run&gt;/colab_meta.json</c> and
    /// <c>colab_status.json</c> (no I/O). Null when neither JSON names a valid creature and skill.
    /// </summary>
    public static ColabRunInfo? ReadColabRun(string? metaJson, string? statusJson, bool hasCard = false)
    {
        static JsonNode? Parse(string? json)
        {
            try
            {
                return string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json);
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
        static DateTimeOffset? Stamp(JsonNode? n) =>
            DateTimeOffset.TryParse(Text(n), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;

        var meta = Parse(metaJson);
        var status = Parse(statusJson);
        if (meta is null && status is null)
            return null;

        var creature = Text(meta?["creature"]) ?? Text(status?["creature"]);
        var skill = Text(meta?["skill"]) ?? Text(status?["skill"]);
        if (creature is null || skill is null || !BehaviourIds.IsValid(creature) || !BehaviourIds.IsValid(skill))
            return null;

        var slug = Text(meta?["slug"]) ?? Text(status?["slug"]);
        var subfolder = slug is not null && IsRunId(slug) ? slug : null;
        var started = Stamp(status?["started_at"]);
        var ended = Stamp(status?["ended_at"]);
        var planned = Int(meta?["warp_iters"]) ?? Int(status?["iters"]);
        var rawStatus = Text(status?["status"]);
        var exitCode = Int(status?["exit_code"]);
        var gpu = Text(status?["gpu"]);
        var lastLine = Text(status?["last_line"]);

        string state;
        string note;
        if (hasCard)
        {
            state = SessionStates.Finished;
            note = gpu is not null
                ? $"Finished on Google Colab GPU ({gpu}): brain, card, and 10-corner results are on this PC."
                : "Finished on Google Colab GPU: brain, card, and 10-corner results are on this PC.";
        }
        else if (string.Equals(rawStatus, "running", StringComparison.OrdinalIgnoreCase))
        {
            state = SessionStates.Running;
            note = lastLine ?? (gpu is not null ? $"Training on Google Colab GPU ({gpu})." : "Training on Google Colab GPU.");
        }
        else if (string.Equals(rawStatus, "finished", StringComparison.OrdinalIgnoreCase) && exitCode == 0)
        {
            state = SessionStates.Finished;
            note = lastLine ?? "Finished on Google Colab GPU.";
        }
        else
        {
            state = SessionStates.Failed;
            note = lastLine ?? "Google Colab GPU run ended without producing a brain.";
        }

        return new ColabRunInfo(new RunIdentity(creature, skill), subfolder, started, planned, state, note,
            state == SessionStates.Running ? null : ended);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}

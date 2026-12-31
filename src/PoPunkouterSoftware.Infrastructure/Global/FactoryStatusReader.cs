using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Reads the training factory's <c>status.json</c> (contract version 1) for <c>/global/factory</c>. Tolerant by design:
/// a missing file, bad JSON or a field of the wrong type never throws; the worst case is the empty state.
/// </summary>
public static class FactoryStatusReader
{
    /// <summary>The status file, relative to the repo root.</summary>
    public const string RelativePath = "scripts/global/.local/unite_factory/status.json";

    /// <summary>Alternate status file path under <c>unite/.local/factory/</c> when present.</summary>
    public const string AlternateRelativePath = "unite/.local/factory/status.json";

    /// <summary>The factory's persistent state file, relative to the repo root.</summary>
    public const string StateRelativePath = "scripts/global/.local/unite_factory/state.json";

    /// <summary>Alternate factory state file path under <c>unite/.local/factory/</c> when present.</summary>
    public const string AlternateStateRelativePath = "unite/.local/factory/state.json";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public const string NotRunMessage = "The factory has not run yet. This page fills in once its first cycle finishes.";

    /// <summary>
    /// Removes references to <paramref name="modelId"/> and its <paramref name="behaviourIds"/> from factory status and
    /// state files so <c>/global/factory</c> reflects a model deletion immediately and future factory cycles do not re-add it.
    /// </summary>
    public static void RemoveModelReferences(string repoRoot, string modelId, IReadOnlyCollection<string>? behaviourIds = null)
    {
        var behSet = behaviourIds is { Count: > 0 }
            ? new HashSet<string>(behaviourIds, StringComparer.OrdinalIgnoreCase)
            : null;
        RewriteJsonFiles(repoRoot, [RelativePath, AlternateRelativePath], root => FilterStatusObject(root, modelId, behSet));
        RewriteJsonFiles(repoRoot, [StateRelativePath, AlternateStateRelativePath], root => FilterStateObject(root, modelId, behSet));
    }

    /// <summary>
    /// Clears all queued/training behaviors and focus state from factory status and state files after Delete all behaviors,
    /// while keeping the factory paused with auto-creation off.
    /// </summary>
    public static void ClearAllBehaviours(string repoRoot)
    {
        RewriteJsonFiles(repoRoot, [RelativePath, AlternateRelativePath], root =>
        {
            root["queue"] = new JsonArray();
            root["training"] = new JsonArray();
            root.Remove("now");
            if (root["factory"] is not JsonObject factory)
            {
                factory = new JsonObject();
                root["factory"] = factory;
            }
            factory["focus_model"] = null;
            factory["focus_complete"] = 0;
            factory["paused"] = true;
            factory["auto_create"] = false;
            if (string.Equals(NodeStr(factory, "mode"), "training", StringComparison.OrdinalIgnoreCase))
                factory["mode"] = "paused";
            return true;
        });

        RewriteJsonFiles(repoRoot, [StateRelativePath, AlternateStateRelativePath], root =>
        {
            root["behaviours_cache"] = new JsonObject();
            root["focus_model"] = null;
            root["attempt_resets"] = new JsonObject();
            root["skill_gen_attempts"] = new JsonObject();
            root["tuned_runs"] = new JsonArray();
            return true;
        });
    }

    /// <summary>
    /// Resets the factory's attempt counter for (<paramref name="creature"/>, <paramref name="skill"/>) in <c>state.json</c>
    /// by recording the current launched-run count in <c>attempt_resets</c>, so a <c>gave_up</c> behavior re-enters the queue.
    /// </summary>
    public static void ResetBehaviourAttempts(string repoRoot, string creature, string skill)
    {
        if (string.IsNullOrWhiteSpace(creature) || string.IsNullOrWhiteSpace(skill))
            return;
        var key = $"{creature}__{skill}";
        RewriteJsonFiles(repoRoot, [StateRelativePath, AlternateStateRelativePath], root =>
        {
            var runs = root["runs"] as JsonObject;
            var launched = root["launched"] as JsonArray;
            var count = 0;
            if (launched is not null && runs is not null)
            {
                foreach (var entry in launched)
                {
                    if (entry is not JsonValue v || !v.TryGetValue<string>(out var runId) || string.IsNullOrWhiteSpace(runId))
                        continue;
                    if (runs[runId] is not JsonObject rec)
                        continue;
                    if (rec["result"] is JsonObject res && res["infra_fail"] is JsonValue inf && inf.TryGetValue<bool>(out var isInfra) && isInfra)
                        continue;
                    var (rc, rs) = ExtractCreatureAndSkill(rec);
                    if (string.Equals(rc, creature, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(rs, skill, StringComparison.OrdinalIgnoreCase))
                    {
                        count++;
                    }
                }
            }

            var resets = root["attempt_resets"] as JsonObject;
            if (resets is null)
            {
                resets = new JsonObject();
                root["attempt_resets"] = resets;
            }
            if (resets[key] is JsonValue existing && existing.TryGetValue<int>(out var prev) && prev == count)
                return false;
            resets[key] = count;
            return true;
        });

        // Also revive any gave_up row in status.json immediately so Home and Software Factory both show it as queued right away.
        RewriteJsonFiles(repoRoot, [RelativePath, AlternateRelativePath], root =>
        {
            if (root["queue"] is not JsonArray queue)
                return false;
            var changed = false;
            foreach (var entry in queue)
            {
                if (entry is not JsonObject o)
                    continue;
                if (!string.Equals(NodeStr(o, "status"), "gave_up", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(NodeStr(o, "creature"), creature, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(NodeStr(o, "skill"), skill, StringComparison.OrdinalIgnoreCase))
                {
                    o["status"] = "queued";
                    o["attempts"] = 0;
                    changed = true;
                }
            }
            return changed;
        });
    }

    private static (string? Creature, string? Skill) ExtractCreatureAndSkill(JsonObject runRec)
    {
        if (runRec["env"] is JsonObject env && NodeStr(env, "COMMAND") is { Length: > 0 } cmd
            && BehaviourRunAdoption.ParseTrainerCommand(cmd) is { } parsed)
        {
            return (parsed.Identity.Creature, parsed.Identity.Skill);
        }
        if (runRec["plan"] is JsonObject plan)
            return (NodeStr(plan, "creature"), NodeStr(plan, "skill"));
        return (null, null);
    }

    private static void RewriteJsonFiles(string repoRoot, string[] relativePaths, Func<JsonObject, bool> filter)
    {
        foreach (var rel in relativePaths)
        {
            var path = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
                continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root)
                    continue;
                if (!filter(root))
                    continue;
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, root.ToJsonString(Indented) + "\n");
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Best-effort cleanup; never fail model deletion on transient factory file locks.
            }
        }
    }

    private static bool FilterStateObject(JsonObject root, string modelId, HashSet<string>? behaviourIds)
    {
        var changed = false;

        foreach (var key in new[] { "characters", "best_seeds", "attempt_resets", "runs", "requests_seen" })
        {
            if (root[key] is not JsonObject dict)
                continue;
            var toRemove = new List<string>();
            foreach (var kv in dict)
            {
                if (KeyMatchesModel(kv.Key, modelId, behaviourIds)
                    || (kv.Value is JsonObject obj && StateEntryMatchesModel(obj, modelId, behaviourIds)))
                {
                    toRemove.Add(kv.Key);
                }
            }
            foreach (var k in toRemove)
            {
                dict.Remove(k);
                changed = true;
            }
        }

        if (root["launched"] is JsonArray launched)
        {
            for (var i = launched.Count - 1; i >= 0; i--)
            {
                if (launched[i] is JsonValue v && v.TryGetValue<string>(out var runId)
                    && KeyMatchesModel(runId, modelId, behaviourIds))
                {
                    launched.RemoveAt(i);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static bool StateEntryMatchesModel(JsonObject obj, string modelId, HashSet<string>? behaviourIds)
    {
        if (EntryMatchesModel(obj, modelId, behaviourIds))
            return true;
        if (obj["plan"] is JsonObject plan && EntryMatchesModel(plan, modelId, behaviourIds))
            return true;
        return false;
    }

    private static bool KeyMatchesModel(string? value, string modelId, HashSet<string>? behaviourIds)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var rest = value.Contains(':') ? value[(value.IndexOf(':') + 1)..] : value;
        if (MatchesBehaviour(rest, modelId, behaviourIds))
            return true;
        return rest.StartsWith(modelId + "/", StringComparison.OrdinalIgnoreCase)
            || rest.Contains("_" + modelId + "_", StringComparison.OrdinalIgnoreCase)
            || rest.Contains("-" + modelId + "-", StringComparison.OrdinalIgnoreCase)
            || rest.EndsWith("_" + modelId, StringComparison.OrdinalIgnoreCase);
    }

    private static bool FilterStatusObject(JsonObject root, string modelId, HashSet<string>? behaviourIds)
    {
        var changed = false;

        if (root["now"] is JsonObject nowObj && EntryMatchesModel(nowObj, modelId, behaviourIds))
        {
            root["now"] = null;
            changed = true;
        }
        else if (root["now"] is JsonArray nowArr && RemoveMatchingEntries(nowArr, modelId, behaviourIds))
        {
            changed = true;
        }

        foreach (var key in new[] { "training", "queue", "results", "recent" })
        {
            if (root[key] is JsonArray arr && RemoveMatchingEntries(arr, modelId, behaviourIds))
                changed = true;
        }

        if (root["factory"] is JsonObject factory)
        {
            if (factory["lanes"] is JsonArray lanes)
            {
                foreach (var lane in lanes.OfType<JsonObject>())
                {
                    if (string.Equals(NodeStr(lane, "creature"), modelId, StringComparison.OrdinalIgnoreCase))
                    {
                        lane["creature"] = null;
                        lane["skill"] = null;
                        lane["busy_until"] = null;
                        lane["manual"] = false;
                        changed = true;
                    }
                }
            }

            if (changed
                && string.Equals(NodeStr(factory, "mode"), "training", StringComparison.OrdinalIgnoreCase)
                && (root["training"] is not JsonArray tr || tr.Count == 0))
            {
                factory["mode"] = "idle";
                factory["note"] = "Idle after model deletion";
            }
        }

        if (root["requests"] is JsonArray reqs)
        {
            for (var i = reqs.Count - 1; i >= 0; i--)
            {
                if (reqs[i] is not JsonObject req)
                    continue;
                if (string.Equals(NodeStr(req, "character"), modelId, StringComparison.OrdinalIgnoreCase))
                {
                    reqs.RemoveAt(i);
                    changed = true;
                    continue;
                }
                if (req["characters"] is JsonArray chars)
                {
                    for (var j = chars.Count - 1; j >= 0; j--)
                    {
                        if (chars[j] is JsonValue v && v.TryGetValue<string>(out var c)
                            && string.Equals(c, modelId, StringComparison.OrdinalIgnoreCase))
                        {
                            chars.RemoveAt(j);
                            changed = true;
                        }
                    }
                }
            }
        }

        return changed;
    }

    private static bool RemoveMatchingEntries(JsonArray arr, string modelId, HashSet<string>? behaviourIds)
    {
        var changed = false;
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i] is JsonObject o && EntryMatchesModel(o, modelId, behaviourIds))
            {
                arr.RemoveAt(i);
                changed = true;
            }
        }
        return changed;
    }

    private static bool EntryMatchesModel(JsonObject o, string modelId, HashSet<string>? behaviourIds)
    {
        var creature = NodeStr(o, "creature") ?? NodeStr(o, "modelId") ?? NodeStr(o, "model_id");
        if (string.Equals(creature, modelId, StringComparison.OrdinalIgnoreCase))
            return true;

        var beh = NodeStr(o, "behaviour");
        if (MatchesBehaviour(beh, modelId, behaviourIds))
            return true;

        if (NodeStr(o, "id") is { Length: > 0 } id)
        {
            var rest = id.Contains(':') ? id[(id.IndexOf(':') + 1)..] : id;
            if (MatchesBehaviour(rest, modelId, behaviourIds))
                return true;
        }

        var runId = NodeStr(o, "run_id") ?? NodeStr(o, "runId");
        if (!string.IsNullOrEmpty(runId))
        {
            if (string.Equals(runId, modelId, StringComparison.OrdinalIgnoreCase)
                || runId.StartsWith(modelId + "_", StringComparison.OrdinalIgnoreCase)
                || runId.Contains("_" + modelId + "_", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool MatchesBehaviour(string? value, string modelId, HashSet<string>? behaviourIds)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (behaviourIds is not null && behaviourIds.Contains(value))
            return true;
        return string.Equals(value, modelId, StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(modelId + "_", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(modelId + "-", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NodeStr(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Overlays live iteration progress from <c>unite/cloud_runs/&lt;run_id&gt;/colab_status.json</c> onto
    /// active Colab rows so the UI reflects real-time step counts between 15-minute factory cycles.</summary>
    private static void OverlayLiveColabProgress(FactoryStatusDto status, string repoRoot)
    {
        if (status.Training.Count == 0)
            return;
        var runsRoot = Path.Combine(repoRoot, "unite", "cloud_runs");
        if (!Directory.Exists(runsRoot))
            return;
        var now = DateTimeOffset.UtcNow;
        var finishedRuns = new List<FactoryTrainingDto>();
        foreach (var t in status.Training)
        {
            if (!string.Equals(t.Device, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(t.RunId))
                continue;
            var statusPath = Path.Combine(runsRoot, t.RunId, "colab_status.json");
            if (!File.Exists(statusPath))
                continue;
            try
            {
                using var stream = new FileStream(statusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;
                if (string.Equals(Str(root, "status"), "finished", StringComparison.OrdinalIgnoreCase))
                {
                    finishedRuns.Add(t);
                    continue;
                }
                if (Long(root, "iter") is { } iter)
                    t.Iter = iter;
                if (Long(root, "iters") is { } iters && iters > 0)
                    t.Iters = iters;
                if (Str(root, "last_line") is { Length: > 0 } lastLine)
                    t.LastLine = lastLine;
                if (t.StartedAt is { } started)
                    t.ElapsedS = Math.Max(0, (now - started).TotalSeconds);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore transient writes while colab_cli_bridge.py atomically replaces colab_status.json.
            }
        }
        if (finishedRuns.Count > 0)
        {
            var finishedIds = finishedRuns.Select(t => t.RunId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            status.Training.RemoveAll(t => t.RunId is { } rid && finishedIds.Contains(rid));
            foreach (var done in finishedRuns)
            {
                foreach (var q in status.Queue)
                {
                    if (!string.Equals(q.Status, "training", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var sameBeh = !string.IsNullOrWhiteSpace(done.Behaviour)
                        && string.Equals(q.Behaviour, done.Behaviour, StringComparison.OrdinalIgnoreCase);
                    var sameCreatureSkill = !string.IsNullOrWhiteSpace(done.Creature)
                        && !string.IsNullOrWhiteSpace(done.Skill)
                        && string.Equals(q.Creature, done.Creature, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(q.Skill, done.Skill, StringComparison.OrdinalIgnoreCase);
                    if (sameBeh || sameCreatureSkill)
                        q.Status = "queued";
                }
                foreach (var lane in status.Factory.Lanes)
                {
                    if (string.Equals(lane.Id, ComputeBackendIds.ColabGpu, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(lane.Creature, done.Creature, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(lane.Skill, done.Skill, StringComparison.OrdinalIgnoreCase))
                    {
                        lane.BusyUntil = null;
                        lane.Creature = null;
                        lane.Skill = null;
                    }
                }
            }
        }
    }

    /// <summary>The owner's own switches show at once, before the factory's next cycle rewrites status.json.</summary>
    private static void ApplyControls(FactoryStatusDto status, string repoRoot, IReadOnlyDictionary<string, string> priorityLabels)
    {
        var controls = FactoryControls.Read(repoRoot);
        status.Factory.Paused = controls.Paused;
        status.Factory.AutoCreate = controls.AutoCreate;
        ApplyPausedMode(status);
        status.Factory.CycleRunning = FactoryControls.IsCycleRunning(repoRoot, DateTimeOffset.UtcNow);
        OverlayLiveColabProgress(status, repoRoot);
        FactoryCharter.OverlayPending(status, repoRoot);
        // A model just built on Home or Software Factory answers its request at once.
        foreach (var (model, character) in FactoryCharacters.Read(repoRoot))
        {
            if (status.Requests.FirstOrDefault(r => r.Id == character.Request) is not { } made || !Directory.Exists(UnitePaths.CreatureDir(repoRoot, model)))
                continue;
            if (!made.Characters.Contains(model))
                made.Characters.Add(model);
            if (!made.KeepOpen)
                made.Status = "done";
        }
        foreach (var r in status.Requests)
        {
            if (r.IsOpen && !r.KeepOpen && r.Character is { Length: > 0 } cid
                && File.Exists(Path.Combine(UnitePaths.CreatureDir(repoRoot, cid), "contract.json")))
            {
                if (!r.Characters.Contains(cid))
                    r.Characters.Add(cid);
                r.Status = "done";
            }
            if (r.IsOpen && r.Id is { } id && controls.Answers.TryGetValue(id, out var answer))
            {
                r.Answer = answer;
                r.Status = "done";
            }
        }

        AddOpenAssetRequestsToQueue(status);
        ApplyPrioritiesOrder(status, priorityLabels);
    }

    /// <summary>Overlays cloud-stored <c>controls.json</c>, <c>priorities.json</c>, requests, attempt resets, and check signals onto a status snapshot.</summary>
    public static FactoryStatusDto ApplyCloudOverlay(
        FactoryStatusDto status,
        JsonObject? controlsNode,
        FactoryPrioritiesDto? priorities,
        IReadOnlyDictionary<string, string>? priorityLabels,
        JsonArray? cloudRequests = null,
        DateTimeOffset? checkRequestedAt = null,
        IReadOnlyDictionary<string, DateTimeOffset>? attemptResets = null,
        IReadOnlyCollection<string>? deletedRequestIds = null)
    {
        FactoryCharter.OverlayCloudRequests(status, cloudRequests, deletedRequestIds);

        if (controlsNode is not null)
        {
            if (controlsNode["paused"] is JsonValue pv && pv.TryGetValue<bool>(out var paused))
                status.Factory.Paused = paused;
            if (controlsNode["auto_create"] is JsonValue acv && acv.TryGetValue<bool>(out var autoCreate))
                status.Factory.AutoCreate = autoCreate;
            ApplyPausedMode(status);
            var answers = FactoryControls.Parse(controlsNode).Answers;
            foreach (var r in status.Requests)
            {
                if (r.IsOpen && r.Id is { } id && answers.TryGetValue(id, out var answer))
                {
                    r.Answer = answer;
                    r.Status = "done";
                }
            }
        }

        if (checkRequestedAt is { } reqAt
            && (status.Factory.LastCycleAt is null || reqAt > status.Factory.LastCycleAt)
            && DateTimeOffset.UtcNow - reqAt < TimeSpan.FromMinutes(30))
        {
            status.Factory.CycleRunning = true;
            if (status.Factory.Mode is "idle" or "paused" or null)
                status.Factory.Note = "Check requested from Azure: waiting for your PC's factory cycle";
        }

        if (attemptResets is { Count: > 0 })
        {
            var generatedAt = status.GeneratedAt ?? status.Factory.LastCycleAt ?? DateTimeOffset.MinValue;
            foreach (var q in status.Queue)
            {
                if (!string.Equals(q.Status, "gave_up", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.IsNullOrWhiteSpace(q.Creature) || string.IsNullOrWhiteSpace(q.Skill))
                    continue;
                var key1 = $"{q.Creature}__{q.Skill}";
                var key2 = $"{q.Creature}/{q.Skill}";
                DateTimeOffset resetAt = default;
                var hasReset = attemptResets.TryGetValue(key1, out resetAt) || attemptResets.TryGetValue(key2, out resetAt);
                if (hasReset && resetAt >= generatedAt)
                {
                    q.Status = "queued";
                    q.Attempts = 0;
                }
            }
        }

        AddOpenAssetRequestsToQueue(status);

        if (priorities is not null)
            status.Priorities = priorities;
        ApplyPrioritiesOrder(status, priorityLabels ?? new Dictionary<string, string>(StringComparer.Ordinal));
        return status;
    }

    private static void AddOpenAssetRequestsToQueue(FactoryStatusDto status)
    {
        // Open named model requests join the unified Software Factory priority queue so models and behaviors can be ordered together.
        var knownAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in status.Queue)
        {
            foreach (var alias in QueueAliases(q))
                knownAliases.Add(alias);
        }
        foreach (var r in status.Requests)
        {
            if (!r.IsOpen || r.KeepOpen || !string.Equals(r.Kind, "asset", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(r.Id))
                continue;
            var qid = $"request:{r.Id}";
            if (!knownAliases.Add(qid))
                continue;
            status.Queue.Add(new FactoryQueueDto
            {
                Id = qid,
                Kind = "model",
                Title = !string.IsNullOrWhiteSpace(r.Title) ? r.Title : r.Id,
                Creature = r.Character,
                Status = "queued",
                Reason = !string.IsNullOrWhiteSpace(r.Detail)
                    ? r.Detail
                    : r.App is { Length: > 0 } app ? $"Needed by {app}" : "Model waiting to be created",
            });
        }
    }

    private static void ApplyPausedMode(FactoryStatusDto status)
    {
        if (status.Factory.Paused && status.Factory.Mode is not ("training" or "off" or "over_budget"))
        {
            status.Factory.Mode = "paused";
            status.Factory.Note = "Paused on the website: nothing new starts until you press Resume";
        }
        else if (!status.Factory.Paused && status.Factory.Mode == "paused" && status.Factory.Enabled is not false)
        {
            status.Factory.Mode = "idle";
            status.Factory.Note = "Resumed: the factory will check what to train on its next cycle";
        }
    }

    private static void ApplyPrioritiesOrder(FactoryStatusDto status, IReadOnlyDictionary<string, string> priorityLabels)
    {
        var knownAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in status.Queue)
        {
            foreach (var alias in QueueAliases(q))
                knownAliases.Add(alias);
        }

        // The owner's saved order shows at once, sorted the way the factory will (their order first, then the rest).
        // Any newly queued behaviour in priorities.json not yet in status.json appears immediately as queued,
        // unless an alias for that same behaviour (e.g. character:grandma-stand for behaviour:grandma_stand) is already present.
        if (status.Priorities is { Order.Count: > 0 } saved)
        {
            // A prior 'promote' result only suppresses re-synthesis if it finished AT OR AFTER priorities were last updated;
            // clicking Retrain on a previously promoted behaviour bumps saved.UpdatedAt past the old run so it shows at once.
            var promoted = status.Results
                .Where(r => !string.IsNullOrWhiteSpace(r.Behaviour)
                    && (r.Accepted == true || string.Equals(r.Verdict, "promote", StringComparison.OrdinalIgnoreCase))
                    && (saved.UpdatedAt is null || r.FinishedAt is null || r.FinishedAt >= saved.UpdatedAt))
                .Select(r => r.Behaviour!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var id in saved.Order)
            {
                if (!id.StartsWith("behaviour:", StringComparison.Ordinal) || !knownAliases.Add(id))
                    continue;
                var bid = id["behaviour:".Length..];
                if (promoted.Contains(bid))
                    continue;
                var title = priorityLabels.TryGetValue(id, out var lbl) ? lbl : bid.Replace('_', ' ');
                var synth = new FactoryQueueDto
                {
                    Id = id,
                    Kind = "behaviour",
                    Behaviour = bid,
                    Title = title,
                    Status = "queued",
                    Reason = "queued for training (starts on next slot)",
                };
                foreach (var alias in QueueAliases(synth))
                    knownAliases.Add(alias);
                status.Queue.Add(synth);
            }

            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < saved.Order.Count; i++)
                rank.TryAdd(saved.Order[i], i);

            foreach (var q in status.Queue)
                q.OwnerRank = RankOf(q) is { } r ? r + 1 : null;
            status.Queue = [.. status.Queue
                .Select((q, i) => (q, i))
                .OrderBy(x => RankOf(x.q) ?? int.MaxValue)
                .ThenBy(x => x.i)
                .Select(x => x.q)];

            int? RankOf(FactoryQueueDto q)
            {
                int? best = null;
                foreach (var alias in QueueAliases(q))
                {
                    if (rank.TryGetValue(alias, out var r) && (best is null || r < best.Value))
                        best = r;
                }
                return best;
            }
        }
        else
        {
            foreach (var q in status.Queue)
                q.OwnerRank = null;
        }

        status.Queue = DeduplicateQueue(status.Queue);
    }

    /// <summary>Every queue ID alias referring to the same item (e.g. <c>character:grandma-stand</c> and <c>behaviour:grandma_stand</c>).</summary>
    public static IEnumerable<string> QueueAliases(FactoryQueueDto q)
    {
        if (!string.IsNullOrWhiteSpace(q.Id))
            yield return q.Id;
        if (!string.IsNullOrWhiteSpace(q.Behaviour))
            yield return $"behaviour:{q.Behaviour}";
        if (!string.IsNullOrWhiteSpace(q.Creature) && !string.IsNullOrWhiteSpace(q.Skill))
        {
            yield return $"character:{q.Creature}-{q.Skill}";
            yield return $"behaviour:{q.Creature}_{q.Skill}";
        }
    }

    private static List<FactoryQueueDto> DeduplicateQueue(List<FactoryQueueDto> items)
    {
        var result = new List<FactoryQueueDto>(items.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in items)
        {
            var keys = QueueAliases(q).ToList();
            if (keys.Count == 0)
            {
                result.Add(q);
                continue;
            }
            if (keys.Any(seen.Contains))
                continue;
            foreach (var k in keys)
                seen.Add(k);
            result.Add(q);
        }
        return result;
    }

    public static FactoryStatusDto ReadFile(string? repoRoot)
    {
        if (repoRoot is null)
            return Empty(NotRunMessage);
        var path = Path.Combine(repoRoot, RelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
            return OverlayOwnerState(Empty(NotRunMessage), repoRoot);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return OverlayOwnerState(Parse(reader.ReadToEnd()), repoRoot);
        }
        catch (IOException ex)
        {
            return OverlayOwnerState(Empty("The factory status file could not be read right now (" + ex.Message + "). It will be tried again."), repoRoot);
        }
        catch (UnauthorizedAccessException ex)
        {
            return OverlayOwnerState(Empty("The factory status file could not be read right now (" + ex.Message + "). It will be tried again."), repoRoot);
        }
    }

    private static FactoryStatusDto OverlayOwnerState(FactoryStatusDto status, string repoRoot)
    {
        var (priorities, labels) = FactoryPriorities.ReadWithLabels(repoRoot);
        status.Priorities = priorities;
        ApplyControls(status, repoRoot, labels);
        return status;
    }

    public static FactoryStatusDto Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Empty("The factory status file is not a JSON object, so it was ignored.");

            var factory = Obj(root, "factory");
            var budget = Obj(root, "budget");
            return new FactoryStatusDto
            {
                HasRun = true,
                GeneratedAt = Date(root, "generated_at"),
                Factory = new FactoryInfoDto
                {
                    Enabled = Bool(factory, "enabled"),
                    Mode = Str(factory, "mode"),
                    Note = Str(factory, "note"),
                    Schedule = Str(factory, "schedule"),
                    Host = Str(factory, "host"),
                    Paused = Bool(factory, "paused") is true,
                    AutoCreate = Bool(factory, "auto_create") is not false,
                    FocusModel = Str(factory, "focus_model"),
                    FocusComplete = (int)(Long(factory, "focus_complete") ?? 0),
                    FocusTarget = (int)(Long(factory, "focus_target") ?? 0),
                    LastCycleAt = Date(factory, "last_cycle_at"),
                    NextCycleAt = Date(factory, "next_cycle_at"),
                    CoolDownUntil = Date(factory, "cool_down_until"),
                    WhyNot = Str(factory, "why_not"),
                    Lanes = [.. Items(factory, "lanes").Select(l => new FactoryLaneDto
                    {
                        Id = Str(l, "id"), Label = Str(l, "label"), On = Bool(l, "on") is true, BusyUntil = Date(l, "busy_until"),
                        Creature = Str(l, "creature"), Skill = Str(l, "skill"), Manual = Bool(l, "manual") is true,
                    })],
                },
                Budget = new FactoryBudgetDto
                {
                    DayUsd = Num(budget, "day_usd"),
                    DayCapUsd = Num(budget, "day_cap_usd"),
                    MonthUsd = Num(budget, "month_usd"),
                    MonthCapUsd = Num(budget, "month_cap_usd"),
                    CpuUsdPerHour = Num(budget, "cpu_usd_per_hour"),
                    GpuUsdPerHour = Num(budget, "gpu_usd_per_hour"),
                },
                Training = [.. Items(root, "training").Select(t => new FactoryTrainingDto
                {
                    RunId = Str(t, "run_id"), Behaviour = Str(t, "behaviour"), Skill = Str(t, "skill"), Creature = Str(t, "creature"),
                    Owner = Str(t, "owner"), Device = Str(t, "device"), StartedAt = Date(t, "started_at"), ElapsedS = Num(t, "elapsed_s"),
                    HoursBudget = Num(t, "hours_budget"), Iter = Long(t, "iter"), Iters = Long(t, "iters"), LastLine = Str(t, "last_line"),
                    BaseBehaviours = [.. Strings(t, "base_behaviours")],
                })],
                Queue = [.. Items(root, "queue").Select(q => new FactoryQueueDto
                {
                    Id = Str(q, "id") ?? (Str(q, "behaviour") is { } bid ? "behaviour:" + bid : null),
                    Title = Str(q, "title"), Kind = Str(q, "kind"), Behaviour = Str(q, "behaviour"), Skill = Str(q, "skill"),
                    Creature = Str(q, "creature"), Score = Num(q, "score"), OwnerRank = (int?)Long(q, "owner_rank"),
                    Importance = Num(q, "importance"), Attempts = (int?)Long(q, "attempts"), MaxAttempts = (int?)Long(q, "max_attempts"),
                    Status = Str(q, "status"), Reason = Str(q, "reason"), StartsAt = Date(q, "starts_at"), Lane = Str(q, "lane"),
                    WaitingFor = Str(q, "waiting_for"),
                    BaseBehaviours = [.. Strings(q, "base_behaviours")],
                })],
                Results = [.. Items(root, "results").Select(r => new FactoryResultDto
                {
                    RunId = Str(r, "run_id"), Behaviour = Str(r, "behaviour"), Skill = Str(r, "skill"), FinishedAt = Date(r, "finished_at"),
                    CornersPassed = (int?)Long(r, "corners_passed"), CornersTotal = (int?)Long(r, "corners_total"),
                    Failing = [.. Strings(r, "failing")], Accepted = Bool(r, "accepted"), Rehearsal = Stages(r),
                    Verdict = Str(r, "verdict"), Summary = Str(r, "summary"),
                })],
                Recent = [.. Items(root, "recent").Select(e => new FactoryEventDto
                {
                    At = Date(e, "at"), Kind = Str(e, "kind"), Behaviour = Str(e, "behaviour"), RunId = Str(e, "run_id"),
                    Ok = Bool(e, "ok"), Summary = Str(e, "summary"),
                })],
                Proposals = [.. Items(root, "proposals").Select(p => new FactoryProposalDto
                {
                    Skill = Str(p, "skill"), Title = Str(p, "title"), Score = Num(p, "score"), Why = Str(p, "why"), Status = Str(p, "status"),
                })],
                Requests = [.. Items(root, "requests").Select(q => new FactoryRequestDto
                {
                    Id = Str(q, "id"), Kind = Str(q, "kind"), Title = Str(q, "title"), Detail = Str(q, "detail"), App = Str(q, "app"),
                    Blocks = [.. Strings(q, "blocks")], CreatedAt = Date(q, "created_at"), Status = Str(q, "status"),
                    Spec = Str(q, "spec"), Answer = Str(q, "answer"), Characters = [.. Strings(q, "characters")],
                    Character = Str(q, "character"), KeepOpen = Bool(q, "keep_open") is true,
                })],
            };
        }
        catch (JsonException ex)
        {
            return Empty("The factory status file is not valid JSON (" + ex.Message + "), so it was ignored.");
        }
    }

    private static FactoryStatusDto Empty(string message) => new() { HasRun = false, Message = message };

    private static JsonElement Obj(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    yield return item;
            }
        }
    }

    private static IEnumerable<string> Strings(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String))
                yield return item.GetString()!;
        }
    }

    private static List<FactoryStageDto> Stages(JsonElement parent)
    {
        var list = new List<FactoryStageDto>();
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty("rehearsal", out var v) && v.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in v.EnumerateObject())
                list.Add(new FactoryStageDto { Stage = p.Name, Result = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString() });
        }
        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static long? Long(JsonElement e, string name) => Num(e, name) is { } d ? (long)Math.Round(d) : null;

    private static DateTimeOffset? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) ? when : null;
}

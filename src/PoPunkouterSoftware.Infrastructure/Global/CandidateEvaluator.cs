using System.Text.Json.Nodes;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Turns a finished run's three files into a candidate with the UNITE contract checks (U1–U11 in docs/architecture.md), with no I/O.
/// The sidecar (<c>policy.json</c>) is written by <c>verify_policy.py --check --write --require-card</c> only when its
/// guard passes, so its presence with <c>status: conforming</c> is the evidence for U3/U4, and its own <c>portable</c>
/// verdict (with reasons) is U9. U10 and U11 are done by Mark Complete.
/// </summary>
public static class CandidateEvaluator
{
    public const double MaxParityDiff = 1e-5;

    /// <summary>R40: every environment is evaluated on at least this many episodes.</summary>
    public const int MinEpisodes = 20;

    /// <summary>What a creature's contract says the interface is (from <c>creatures/&lt;creature&gt;/contract.json</c>).</summary>
    /// <param name="ContractMajor">The contract's <c>contract_version</c> (R46); 1 when it has none.</param>
    public sealed record ContractFacts(string InterfaceSha256, int NObs, int NAction, int EnvelopeVersion, int ContractMajor = 1);

    /// <summary>
    /// The current envelope's <c>envelope_version</c> from <c>unite/training-envelope.json</c>; 2 when it cannot be
    /// read. U6 compares a brain's sidecar against this, so the check follows the envelope instead of a fixed number.
    /// </summary>
    public static int ReadEnvelopeVersion(string? envelopeJson) =>
        Parse(envelopeJson)?["envelope_version"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 2;

    /// <summary>Reads the facts the checks need from a creature's contract.json; null when it is not one.</summary>
    public static ContractFacts? ReadContract(string? contractJson, int envelopeVersion = 2)
    {
        var c = Parse(contractJson);
        var sha = c?["hashes"]?["interface_sha256"]?.GetValue<string>();
        var nObs = c?["observation"]?["n_obs"]?.GetValue<int>();
        var nAct = c?["action"]?["n_action"]?.GetValue<int>();
        var major = c?["contract_version"] is JsonValue mv && mv.TryGetValue<int>(out var m) ? m : 1;
        return sha is null || nObs is null || nAct is null ? null : new ContractFacts(sha, nObs.Value, nAct.Value, envelopeVersion, major);
    }

    /// <summary>
    /// The candidate for <paramref name="session"/>, or null when there is no sidecar to name it by (no policy hash).
    /// Missing or malformed card / eval files fail their checks with a reason rather than throwing.
    /// </summary>
    public static BehaviourCandidateDto? Evaluate(UniteBehaviourSession session, DateTimeOffset producedAt,
        string? sidecarJson, string? cardJson, string? evalJson, ContractFacts contract, string creature = UniteBehaviourCatalog.R1)
    {
        var sc = Parse(sidecarJson);
        var sha = Str(sc, "policy_sha256");
        if (sc is null || sha is null)
            return null;

        var card = Parse(cardJson);
        var evalNode = Parse(evalJson) ?? card?["eval"]?["corners"];
        var corners = ReadCorners(evalNode);
        var bonusCorners = ReadCorners(card?["eval"]?["bonus_corners"]);
        var minEpisodes = evalNode is JsonObject eo && eo.Count > 0
            ? eo.Select(kv => kv.Value?["episodes"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0).Min()
            : 0;
        var tier = Str(sc, "tier") ?? Str(card, "tier") ?? "";
        var steps = card?["trainer"]?["env_steps"]?.GetValue<long>() ?? 0;
        var parity = card?["trainer"]?["ort_vs_torch_max_abs_diff"]?.GetValue<double>();
        var portable = Bool(sc, "portable");
        var posture = Str(sc, "posture") ?? "standing";
        var appScene = sc?["app_scene"];
        // UNITE v4: scope (portable / posture / app) + ready replace the per-scope flags. A v3 sidecar has no scope,
        // so it is read the old way until its brain is re-certified.
        var scope = Str(sc, "scope")
            ?? (appScene is not null ? "app" : !string.Equals(posture, "standing", StringComparison.OrdinalIgnoreCase) ? "posture" : "portable");
        var isPosture = scope == "posture";
        var ready = sc?["ready"] is not null ? Bool(sc, "ready")
            : scope == "app" ? Bool(sc, "app_ready")
            : isPosture ? Bool(sc, "posture_portable")
            : portable;
        var notPortable = Strings(sc?["not_ready_reasons"] ?? sc?[isPosture ? "posture_not_portable_reasons" : "not_portable_reasons"]);
        var conforming = Str(sc, "status") == "conforming";
        // An app brain has the contract's inputs plus its scene's extra block, and is ready for its own app.
        var appExtra = appScene is null ? 0 : Int(appScene, "n_extra") ?? 0;
        var appName = appScene is null ? null : Str(appScene, "app");

        var checks = new List<ContractCheckDto>();
        void Add(string id, bool ok, string? why) =>
            checks.Add(Check(id, ok ? ContractChecks.Pass : ContractChecks.Fail, ok ? null : why));

        Add("U1", Str(sc, "creature") == creature,
            $"trained for '{Str(sc, "creature")}', not the behaviour's model ({creature})");
        Add("U2", Str(sc, "interface_sha256") == contract.InterfaceSha256
                  && Int(sc, "n_obs") == contract.NObs + appExtra && Int(sc, "n_action") == contract.NAction,
            $"interface {Short(Str(sc, "interface_sha256"))} ({Int(sc, "n_obs")} in, {Int(sc, "n_action")} out) is not the contract's " +
            $"{Short(contract.InterfaceSha256)} ({contract.NObs}{(appExtra > 0 ? $" + {appExtra} app" : "")} in, {contract.NAction} out)");
        Add("U3", conforming && Int(sc, "opset") > 0, "the export guard did not pass (verify_policy.py)");
        Add("U4", conforming && sha.Length == 64 && Str(sc, "mujoco") is not null, "the sidecar is incomplete");
        Add("U5", parity is { } d && d <= MaxParityDiff,
            parity is { } p ? $"ONNX vs trainer differ by {p:0.0e} (> {MaxParityDiff:0e0})" : "the card has no parity number");
        var envVersion = Int(sc, "envelope_version");
        // Envelope v5 and v6 keep the exact v4 physical training ranges and only tune eval gates / add the
        // virtual-model 5-corner tier, so existing v4 and v5 sidecars stay U6-compatible alongside v6.
        var envCompatible = envVersion == contract.EnvelopeVersion
                            || (contract.EnvelopeVersion == 5 && envVersion == 4)
                            || (contract.EnvelopeVersion == 6 && envVersion is 4 or 5);
        Add("U6", envCompatible
                  && !notPortable.Any(r => r.Contains("training standard", StringComparison.OrdinalIgnoreCase)),
            $"envelope v{envVersion}, not v{contract.EnvelopeVersion}" +
            (notPortable.FirstOrDefault(r => r.Contains("training standard", StringComparison.OrdinalIgnoreCase)) is { } std ? $": {std}" : ""));
        Add("U7", card is not null && Str(sc, "training_card") is not null, "no training card (policy.training.json)");
        var sandbox = UniteSandbox.IsEnabled;
        var isPhysicalRobot = UniteCorners.IsPhysicalRobot(creature);
        var needCorners = posture switch { "gantry" => 5, "supine" => 7, _ => isPhysicalRobot ? 10 : 5 };
        var (mandatoryCorners, _) = UniteCorners.Split(creature, corners, posture);
        var failed = mandatoryCorners.Where(c => !c.Value).Select(c => c.Key).ToList();
        var mandatoryKeys = mandatoryCorners.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var mandatoryMinEpisodes = evalNode is JsonObject evalObj && mandatoryKeys.Count > 0
            ? evalObj.Where(kv => mandatoryKeys.Contains(kv.Key))
                .Select(kv => kv.Value?["episodes"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0)
                .DefaultIfEmpty(0)
                .Min()
            : minEpisodes;
        var u8Ok = sandbox
            ? mandatoryCorners.Count >= needCorners && mandatoryMinEpisodes >= 1
            : mandatoryCorners.Count >= needCorners && failed.Count == 0 && mandatoryMinEpisodes >= MinEpisodes;
        Add("U8", u8Ok,
            mandatoryCorners.Count < needCorners ? $"only {mandatoryCorners.Count} of {needCorners} required environments were checked"
            : failed.Count > 0 ? $"failed in {string.Join(", ", failed)}"
            : $"only {mandatoryMinEpisodes} episode(s) per environment; R40 needs at least {MinEpisodes}");
        var u9Ok = sandbox ? conforming : ready;
        Add("U9", u9Ok,
            appScene is not null && !sandbox ? $"app brain for {appName}: the card has errors (not ready)"
            : notPortable.Count > 0 ? string.Join("; ", notPortable.Take(3))
            : isPosture ? $"the sidecar does not say ready ({posture})" : "the sidecar does not say ready");
        checks.Add(Check("U10", ContractChecks.AtComplete, "Mark Complete publishes it (brains.py publish)."));
        checks.Add(Check("U11", ContractChecks.AtComplete, "Mark Complete writes it (run_report.py)."));

        return new BehaviourCandidateDto
        {
            PolicySha256 = sha,
            RunId = session.RunId,
            Target = session.Target,
            ProducedAt = producedAt,
            Tier = tier,
            Portable = portable,
            Scope = scope,
            Ready = ready,
            RobotReady = Bool(sc, "robot_ready"),
            EnvSteps = steps,
            Corners = corners,
            BonusCorners = bonusCorners,
            Checks = checks,
            MeetsContract = checks.All(c => c.State != ContractChecks.Fail),
            ContractMajor = UniteContractMajors.FromSidecar(Int(sc, "contract_version"), Str(sc, "mujoco")),
            CurrentContractMajor = contract.ContractMajor,
            UniteVersion = Str(sc, "unite_version"),
        };
    }

    /// <summary>
    /// True when two readings of one brain say the same thing: tier, portable, robot-ready, contract verdict and every
    /// environment. A stored candidate is rewritten only when its run folder now says otherwise (evaluated again).
    /// </summary>
    public static bool SameVerdict(BehaviourCandidateDto a, BehaviourCandidateDto b) =>
        a.Tier == b.Tier && a.Portable == b.Portable && a.Scope == b.Scope && a.Ready == b.Ready && a.RobotReady == b.RobotReady && a.MeetsContract == b.MeetsContract
        && a.Corners.Count == b.Corners.Count
        && a.Corners.All(kv => b.Corners.TryGetValue(kv.Key, out var held) && held == kv.Value)
        && a.BonusCorners.Count == b.BonusCorners.Count
        && a.BonusCorners.All(kv => b.BonusCorners.TryGetValue(kv.Key, out var held) && held == kv.Value);

    /// <summary>eval.json / card.eval.corners: <c>{corner: {pass: bool, ...}}</c> → <c>{corner: held up}</c>.</summary>
    private static Dictionary<string, bool> ReadCorners(JsonNode? node) =>
        node is JsonObject o
            ? o.Where(kv => kv.Value is JsonObject).ToDictionary(kv => kv.Key, kv => kv.Value!["pass"]?.GetValue<bool>() ?? false)
            : [];

    private static ContractCheckDto Check(string id, string state, string? reason)
    {
        var def = ContractChecks.All.Single(c => c.Id == id);
        return new ContractCheckDto { Id = id, Label = def.Label, Rule = def.Rule, State = state, Reason = reason };
    }

    private static JsonNode? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonNode? n, string key) => n?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonNode? n, string key) => n?[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static bool Bool(JsonNode? n, string key) => n?[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static List<string> Strings(JsonNode? n) =>
        n is JsonArray a ? a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : [];

    private static string Short(string? sha) => TextFormat.ShortSha(sha, "none");
}

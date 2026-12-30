using PoPunkouterSoftware.Infrastructure;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Api;

/// <summary>
/// Automated reward-shaping critic &amp; early-stop heuristic (item 16): evaluates recent training session telemetry
/// and candidate eval scores deterministically to detect stalled plateaus, repeated failures, and NaN/Inf instability —
/// saving wasted GCP Spot GPU hours — and optionally enriches the verdict with a cheap Azure OpenAI critique.
/// </summary>
public sealed class TrainingCriticService(AiTriageService ai, IConfiguration config)
{
    public sealed record CriticVerdict(
        string BehaviourId,
        string Decision,
        bool RecommendEarlyStop,
        double Confidence,
        List<string> Signals,
        string Summary,
        string? SuggestedRewardPatch,
        string Model);

    public async Task<CriticVerdict> EvaluateAsync(
        UniteBehaviourRecord behaviour,
        IReadOnlyList<UniteBehaviourSession> sessions,
        IReadOnlyList<BehaviourCandidateDto> candidates,
        UniteGeneratedSkillRecord? skill,
        CancellationToken ct = default)
    {
        var ordered = sessions.OrderBy(s => s.StartedAt).ToList();
        var latest = ordered.LastOrDefault();
        var signals = new List<string>();
        var earlyStop = false;
        var decision = "continue";
        double confidence = 0.65;

        if (latest is null)
        {
            return new CriticVerdict(
                behaviour.Id, "no_data", false, 1.0,
                ["No training sessions recorded yet."],
                "Start an initial training run before running the reward critic.",
                null, "heuristic");
        }

        // 1. Check repeated failed/stopped sessions.
        var recent = ordered.TakeLast(3).ToList();
        var failedCount = recent.Count(s => string.Equals(s.State, SessionStates.Failed, StringComparison.OrdinalIgnoreCase));
        if (failedCount >= 2)
        {
            signals.Add($"{failedCount}/{recent.Count} recent runs failed.");
            decision = "early_stop";
            earlyStop = true;
            confidence = 0.9;
        }

        // 2. Check plateau across recent candidate evaluation pass rates / scores.
        var scores = candidates
            .OrderBy(c => c.ProducedAt)
            .Select(c => (Passed: c.Corners.Values.Count(v => v), Total: Math.Max(1, c.Corners.Count)))
            .TakeLast(4)
            .ToList();
        if (scores.Count >= 3)
        {
            var passed = scores.Select(s => s.Passed).ToList();
            var total = scores[^1].Total;
            var span = passed.Max() - passed.Min();
            if (span == 0 && passed[^1] < total)
            {
                signals.Add($"Plateau detected: last {scores.Count} candidates all passed {passed[^1]}/{total} corners.");
                decision = "tune_reward";
                earlyStop = true;
                confidence = Math.Max(confidence, 0.82);
            }
            else if (passed[^1] > passed[0])
            {
                signals.Add($"Positive trend: passed corners improved {passed[0]}/{total} -> {passed[^1]}/{total}.");
            }
        }

        // 3. Check NaN/Inf instability clues inside session notes.
        if (recent.Any(s => (s.Note ?? "").Contains("nan", StringComparison.OrdinalIgnoreCase)
                            || (s.Note ?? "").Contains("inf", StringComparison.OrdinalIgnoreCase)
                            || (s.Note ?? "").Contains("diverg", StringComparison.OrdinalIgnoreCase)))
        {
            signals.Add("Non-finite (NaN/Inf/divergence) instability noted in recent runs.");
            decision = "early_stop";
            earlyStop = true;
            confidence = 0.94;
        }

        if (signals.Count == 0)
            signals.Add($"Latest session state: {latest.State} (target {latest.Target}). No anomalies detected.");

        var heuristicSummary = decision switch
        {
            "early_stop" => "Early stop recommended to avoid wasting GPU budget; fix stability or reward shaping before retrying.",
            "tune_reward" => "Training appears plateaued; tighten task reward shaping or adjust curriculum before spending more GPU time.",
            _ => "Training signals look healthy — continue or evaluate next checkpoint.",
        };

        if (!ai.IsEnabled)
            return new CriticVerdict(behaviour.Id, decision, earlyStop, confidence, signals, heuristicSummary, null, "heuristic");

        var fastDep = config["AzureOpenAI:FastDeployment"] is { Length: > 0 } fd ? fd : AiTriageService.DefaultDeployment;
        var sys = "You are a concise RL training critic. Given training signals and optional reward snippet, return 2 sentences max: whether to stop/tune/continue and one concrete reward_torch tweak.";
        var usr = $"Behaviour: {behaviour.Title} ({behaviour.Skill}) on {behaviour.Creature}\n" +
                  $"Requirements: {behaviour.Requirements}\n" +
                  $"Heuristic verdict: {decision} (earlyStop={earlyStop})\n" +
                  $"Signals:\n- {string.Join("\n- ", signals)}\n" +
                  (skill is not null ? $"Current reward excerpt:\n{TextFormat.Truncate(skill.Code, 900)}" : "Built-in skill.");
        var completion = await ai.CompleteAsync(sys, usr, maxCompletionTokens: 280, fastDep, imageDataUrl: null, ct: ct);
        if (!completion.Available || string.IsNullOrWhiteSpace(completion.Summary))
            return new CriticVerdict(behaviour.Id, decision, earlyStop, confidence, signals, heuristicSummary, null, "heuristic");

        return new CriticVerdict(
            behaviour.Id,
            decision,
            earlyStop,
            confidence,
            signals,
            completion.Summary.Trim(),
            decision == "tune_reward" ? "Clamp reward terms with torch.clamp(..., -5.0, 5.0) and penalize excessive action rate." : null,
            completion.Model ?? fastDep);
    }
}

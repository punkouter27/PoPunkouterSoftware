using System.Globalization;
using System.Runtime.InteropServices;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// How a behaviour trains (docs/architecture.md, R1 behaviour workshop), with no I/O: the UNITE reference trainer on the behaviour's creature, the same schedule on the
/// laptop and in the cloud, and the rules for when Start and Continue are allowed. Built per behaviour, never from the
/// hand-edited job catalog.
/// </summary>
public static class BehaviourTrainingPlan
{
    /// <summary>Release tier needs ≥ 10⁷ env steps (R41): 3910 iterations × 40 envs × 64 steps = 10.0M (CPU; the laptop GPU runs <see cref="TrainingSchedule.GpuIterations"/>).</summary>
    public const int Iterations = TrainingSchedule.Iterations;
    public const int NumEnvs = TrainingSchedule.NumEnvs;
    public const int StepsPerEnv = TrainingSchedule.StepsPerEnv;
    public const int Workers = 8;

    /// <summary>Pins shared with <c>unite/python-pins.json</c> and <c>cloud_jobs.json</c>.</summary>
    public const string Packages = "mujoco==4.2.0 numpy==2.5.5 onnx==1.23.2 onnxruntime==1.32.0 torch==2.14.1";

    /// <summary>The GPU stack (unite_train.py docstring): MuJoCo Warp plus CUDA torch from the PyTorch cu130 index.</summary>
    public const string GpuPackages = "mujoco==4.2.0 mujoco-warp==4.2.0 warp-lang==1.19.0 numpy==2.5.5 onnx==1.23.2 onnxruntime==1.32.0 torch==2.14.1+cu130";

    public const string GpuIndex = "--extra-index-url https://download.pytorch.org/whl/cu130 --index-strategy unsafe-best-match";

    public const string TrainerDir = "unite/tools";

    /// <summary>Cloud runs write here (synced to the bucket); git-ignored.</summary>
    public const string CloudRunsDir = "unite/cloud_runs";

    /// <summary>Laptop runs write here; git-ignored, since brains never enter this public repo.</summary>
    public const string LaptopRunsDir = "unite/behaviour_runs";

    public const double MinHours = 0.25;
    public const double MaxHours = 12;

    /// <summary><c>&lt;behaviour&gt;_&lt;yyyyMMdd_HHmmss&gt;</c>: sortable, a valid folder and GCS name, and a valid VM label.</summary>
    public static string RunId(string behaviourId, DateTimeOffset now) =>
        $"{behaviourId}_{now.UtcDateTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The trainer's arguments after <c>unite_train.py</c>, the same on both targets. A fine-tune (<paramref name="improveFrom"/>,
    /// unite_train.py --resume-from) trains on the full envelope from its first iteration (<c>--curriculum full</c>), as
    /// does the Continue of one (<paramref name="fullCurriculum"/>): the staged curriculum would restart it at nominal.
    /// </summary>
    public static string TrainerArgs(UniteBehaviourRecord b, string outDir, string? continueFrom, string? improveFrom = null, bool quick = false,
        bool gpu = false, bool fullCurriculum = false, string? skillSpecPath = null, double? stepsPerSecond = null,
        string? algo = null, int? peftRank = null, bool? useAmpStyle = null)
    {
        var baseIters = TrainingSchedule.PlannedIterations(gpu, quick, b.Skill);
        var plannedIters = TrainingSchedule.PlannedIterations(gpu, quick, b.Skill, b.MinTrainingHours, stepsPerSecond);
        var extraHarden = !quick && b.HardenExtraTime && plannedIters > baseIters && !TrainingSchedule.IsPostureSkill(b.Skill);
        var standBaseHarden = !quick && !extraHarden
            && string.Equals(b.Skill, BehaviourSkills.Stand, StringComparison.OrdinalIgnoreCase)
            && plannedIters >= 1000;
        var harden = extraHarden || standBaseHarden;
        var hardenAfter = extraHarden ? baseIters : (int)Math.Round(plannedIters * 0.70);
        var getupTuning = !quick
            && (string.Equals(b.Skill, "getup", StringComparison.OrdinalIgnoreCase)
                || string.Equals(b.Skill, "get_up", StringComparison.OrdinalIgnoreCase));
        var useSuperMimic = algo is not null
            ? string.Equals(algo.Trim(), "supermimic", StringComparison.OrdinalIgnoreCase)
            : b.UseSuperMimic;
        var resolvedPeft = peftRank ?? (b.UseLoRaPeft ? 8 : 0);
        var clampedPeft = resolvedPeft is > 0 and <= 64 ? resolvedPeft : 0;
        var useAmp = useAmpStyle ?? b.UseAmpStyle;
        return (gpu
            ? $"--backend warp --creature {b.Creature} --skill {b.Skill} --app UNITE " +
              $"--iters {plannedIters} " +
              $"--num-envs {TrainingSchedule.GpuNumEnvs} --steps {TrainingSchedule.GpuStepsPerEnv} --out {outDir}"
            : $"--creature {b.Creature} --skill {b.Skill} --app UNITE --iters {plannedIters} --num-envs {NumEnvs} --steps {StepsPerEnv} " +
              $"--cpu --workers {Workers} --out {outDir}")
        + (getupTuning ? " --desired-kl 0.02 --reward-scale alive=0.1,upright=2.0,action_l2=0.25,action_rate=0.25,torque_l2=0.5,joint_limit=2.0" : "")
        + (harden ? $" --harden --harden-after {hardenAfter}" : "")
        + (skillSpecPath is not null ? $" --skill-spec {skillSpecPath}" : "")
        + (useSuperMimic ? " --algo supermimic" : "")
        + (clampedPeft > 0 ? $" --peft-rank {clampedPeft}" : "")
        + (useAmp ? " --amp-motions auto" : "")
        + (continueFrom is not null ? $" --continue-from {continueFrom}" : improveFrom is not null ? $" --resume-from {improveFrom}" : "")
        + (fullCurriculum || (continueFrom is null && improveFrom is not null) ? " --curriculum full" : "");
    }

    /// <summary>True for skills whose start state conflicts with standing/walking (e.g. supine get-up recovery).</summary>
    public static bool IsScratchOnlySkill(string? skill) =>
        BehaviourInheritance.IsScratchOnlySkill(skill);

    /// <summary>Preferred direct base skill to warm-start <paramref name="skill"/> from, or null for root/scratch-only skills.</summary>
    public static string? ResolveBaseSkill(string? skill, string? explicitBase = null) =>
        BehaviourInheritance.ResolveDirectParent(skill, explicitParent: null, generatedBase: explicitBase);

    /// <summary>Ordered inheritance chain of ancestor skills from root ancestor to direct parent (e.g. <c>["stand", "walk"]</c> for <c>run</c>).</summary>
    public static List<string> ResolveInheritanceChain(
        string? skill,
        string? explicitParent = null,
        string? generatedBase = null,
        Func<string, (string? ExplicitParent, string? GeneratedBase)>? lookup = null) =>
        BehaviourInheritance.ResolveChain(skill, explicitParent, generatedBase, lookup);

    /// <summary>A finished brain a new run could start from: its behaviour, its candidate, session and optional body type (archetype).</summary>
    public sealed record SeedBrain(UniteBehaviourRecord Behaviour, BehaviourCandidateDto Candidate, UniteBehaviourSession? Session, string? BodyType = null);

    /// <summary>
    /// What a new run of <paramref name="b"/> on <paramref name="target"/> starts from when the owner does not pick
    /// "from scratch": the Complete version Improve trains from (<paramref name="basis"/>), else the behaviour's own best
    /// brain, else the best brain of its matching <paramref name="baseSkill"/> (or another behaviour of the same model),
    /// else (when <paramref name="bodyType"/> is a shared UNITE archetype like humanoid) the best brain of another model
    /// sharing that archetype socket so newly imported FBXs do not have to train from random weights.
    /// </summary>
    public static BehaviourSeedDto? Seed(UniteBehaviourRecord b, string target, BehaviourVersionDto? basis, IEnumerable<SeedBrain> brains,
        string bucketRoot, Func<string, bool>? laptopCheckpointExists = null, string? bodyType = null, string? baseSkill = null)
    {
        if (basis is not null)
        {
            if (basis.Target != target)
                return null;
            if (target == TrainingTargets.Cloud && IsColabCheckpoint(basis.RunId))
                return null;
            return new BehaviourSeedDto
            {
                Target = target,
                Kind = "version",
                RunId = basis.RunId,
                BehaviourTitle = b.Title,
                Skill = b.Skill,
                Creature = CreatureOf(b),
                Version = basis.Version,
                CornersHeld = basis.Result.Corners.Count > 0 ? basis.Result.Corners.Count(c => c.Value) : null,
                Corners = basis.Result.Corners.Count > 0 ? basis.Result.Corners.Count : null,
                Checkpoint = VersionCheckpoint(basis, bucketRoot),
            };
        }

        var creature = CreatureOf(b);
        var scratchOnly = IsScratchOnlySkill(b.Skill) || BehaviourInheritance.IsExplicitScratch(b.ParentSkill);
        var chain = scratchOnly
            ? []
            : ResolveInheritanceChain(b.Skill, b.ParentSkill, baseSkill);
        // Priority rank along the inheritance chain: direct parent gets highest rank, then grandparent (e.g. Stand for Run).
        var chainRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < chain.Count; i++)
            chainRank[chain[i]] = i + 1;
        var best = brains
            .Where(x => !x.Behaviour.Retired && x.Candidate.Target == target)
            .Where(x => target != TrainingTargets.Cloud || !IsColabCheckpoint(x.Candidate.RunId, x.Session?.Checkpoint))
            .Where(x => x.Candidate.Corners.Count == 0 || x.Candidate.Corners.Values.Any(v => v))
            .Where(x => !scratchOnly || x.Behaviour.Id == b.Id)
            .Where(x => CreatureOf(x.Behaviour) == creature)
            .Where(x => UniteContractMajors.Problem(x.Candidate.ContractMajor, x.Candidate.CurrentContractMajor) is null)
            .Select(x => (Brain: x, Checkpoint: SeedCheckpoint(x, bucketRoot)))
            .Where(x => target != TrainingTargets.Laptop || laptopCheckpointExists is null || laptopCheckpointExists(x.Brain.Candidate.RunId))
            .OrderByDescending(x => x.Brain.Behaviour.Id == b.Id)
            .ThenByDescending(x => CreatureOf(x.Brain.Behaviour) == creature)
            .ThenByDescending(x => string.Equals(x.Brain.Behaviour.Skill, b.Skill, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => chainRank.TryGetValue(x.Brain.Behaviour.Skill, out var rank) ? rank : 0)
            .ThenByDescending(x => x.Brain.Candidate.Corners.Count(c => c.Value))
            .ThenByDescending(x => x.Brain.Candidate.MeetsContract)
            .ThenByDescending(x => x.Brain.Candidate.ProducedAt)
            .FirstOrDefault();
        if (best.Brain is not { } brain)
            return null;
        var brainCreature = CreatureOf(brain.Behaviour);
        return new BehaviourSeedDto
        {
            Target = target,
            Kind = brain.Behaviour.Id == b.Id ? "own" : brainCreature == creature ? "model" : "archetype",
            RunId = brain.Candidate.RunId,
            BehaviourTitle = brain.Behaviour.Title,
            Skill = brain.Behaviour.Skill,
            Creature = brainCreature,
            CornersHeld = brain.Candidate.Corners.Count > 0 ? brain.Candidate.Corners.Count(c => c.Value) : null,
            Corners = brain.Candidate.Corners.Count > 0 ? brain.Candidate.Corners.Count : null,
            Checkpoint = best.Checkpoint,
        };
    }

    /// <summary>Headless Colab runs keep checkpoints on the PC rather than in GCS, so a GCP Spot VM cannot download them.</summary>
    private static bool IsColabCheckpoint(string? runId, string? checkpoint = null) =>
        (!string.IsNullOrWhiteSpace(runId) && runId.StartsWith("factory_colab_", StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(checkpoint) && !checkpoint.StartsWith("gs://", StringComparison.OrdinalIgnoreCase));

    /// <summary>A finished run's final checkpoint (<c>latest.pt</c>, written with its brain): in the run folder on the laptop
    /// (as the trainer, in <see cref="TrainerDir"/>, sees it), beside the session's checkpoint in the bucket (a catalog job's
    /// sub-folder included).</summary>
    private static string SeedCheckpoint(SeedBrain brain, string bucketRoot) => brain.Candidate.Target == TrainingTargets.Laptop
        ? $"../behaviour_runs/{brain.Candidate.RunId}/latest.pt"
        : (brain.Session?.Checkpoint is { } ckpt && ckpt.StartsWith("gs://", StringComparison.Ordinal)
            ? ckpt
            : CloudCheckpoint(bucketRoot, brain.Candidate.RunId)).Replace("/checkpoint.pt", "/latest.pt", StringComparison.Ordinal);

    private static string CreatureOf(UniteBehaviourRecord b) => UniteCreatures.OrDefault(b.Creature);

    /// <summary>Where a version's final checkpoint (<c>latest.pt</c>) is: in the bucket for a cloud run, the run folder on the laptop.</summary>
    public static string VersionCheckpoint(BehaviourVersionDto v, string bucketRoot) => v.Target == TrainingTargets.Cloud
        ? CloudCheckpoint(bucketRoot, v.RunId).Replace("/checkpoint.pt", "/latest.pt", StringComparison.Ordinal)
        : $"../behaviour_runs/{v.RunId}/latest.pt";

    /// <summary>A cloud run's checkpoint under the bucket root (<c>gs://bucket</c>): the VM syncs <see cref="CloudRunsDir"/> under jobs/&lt;run&gt;/.</summary>
    public static string CloudCheckpoint(string bucketRoot, string runId) =>
        $"{bucketRoot.TrimEnd('/')}/jobs/{runId}/{CloudRunsDir}/{runId}/checkpoint.pt";

    /// <summary>A laptop run's folder, relative to the repo root.</summary>
    public static string LaptopRunFolder(string runId) => $"{LaptopRunsDir}/{runId}";

    /// <summary>
    /// The one-off cloud job for this behaviour: clone this repo, set up the pinned packages, (for an AI-generated skill)
    /// materialize its validated plug-in and spec JSON, (for a Continue) fetch the stopped run's checkpoint from the
    /// bucket, then train. <c>{run_id}</c> is filled in at launch.
    /// </summary>
    public static GlobalCloudJobDto CloudJob(UniteBehaviourRecord b, string? continueCheckpointUri, double hours, string? improveCheckpointUri = null,
        bool quick = false, bool fullCurriculum = false, UniteGeneratedSkillRecord? generatedSkill = null, double? stepsPerSecond = null,
        string? algo = null, int? peftRank = null, bool? useAmpStyle = null)
    {
        var source = continueCheckpointUri ?? improveCheckpointUri;
        var fetch = source is null
            ? ""
            : $"gcloud storage cp --quiet {Quote(source)} ../cloud_runs/{{run_id}}.from.pt && ";
        var skillSetup = "";
        string? skillSpecArg = null;
        if (generatedSkill is not null)
        {
            var pyFile = $"{generatedSkill.SkillId}.py";
            var codeB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(generatedSkill.Code));
            var specB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(generatedSkill.ToTrainerSpecJson(pyFile)));
            var skillDir = "../cloud_runs/{run_id}_skill";
            skillSetup = $"mkdir -p {skillDir} && printf '%s' '{codeB64}' | base64 -d > {skillDir}/{pyFile} && " +
                         $"printf '%s' '{specB64}' | base64 -d > {skillDir}/skill.json && ";
            skillSpecArg = $"{skillDir}/skill.json";
        }
        var resume = continueCheckpointUri is null ? null : "../cloud_runs/{run_id}.from.pt";
        var improve = continueCheckpointUri is null && improveCheckpointUri is not null ? "../cloud_runs/{run_id}.from.pt" : null;
        return new GlobalCloudJobDto
        {
            Id = $"bhv_{b.Id}",
            Label = $"Behaviour {b.Title} (UNITE {b.Creature}, {b.Skill})",
            Repo = "PoPunkouterSoftware",
            Source = "PoPunkouterSoftware",
            Device = "cpu",
            Cwd = TrainerDir,
            Setup = $"uv venv --python 3.12 .venv && uv pip install --python .venv/bin/python {Packages} --torch-backend=cpu",
            Command = $"mkdir -p ../cloud_runs && {skillSetup}{fetch}.venv/bin/python -u unite_train.py {TrainerArgs(b, "../cloud_runs/{run_id}", resume, improve, quick, fullCurriculum: fullCurriculum, skillSpecPath: skillSpecArg, stepsPerSecond: stepsPerSecond, algo: algo, peftRank: peftRank, useAmpStyle: useAmpStyle)}",
            Hours = quick ? MinHours : ClampHours(Math.Max(hours, b.MinTrainingHours ?? 0)),
            TimeoutGraceMinutes = 10,
            SelfLimiting = true,
            Artifacts = [CloudRunsDir],
        };
    }

    /// <summary>uv's Python for laptop runs.</summary>
    public const string DefaultPython = "3.12";

    /// <summary>
    /// torch has no win_arm64 wheels, so a Windows ARM laptop runs the x64 build of Python 3.12 under Windows' x64
    /// emulation, where the pinned win_amd64 wheels install.
    /// </summary>
    public const string WindowsArm64Python = "cpython-3.12-windows-x86_64-none";

    /// <summary>The Python request for this machine's laptop runs.</summary>
    public static string LaptopPython() =>
        OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64 ? WindowsArm64Python : DefaultPython;

    /// <summary>The command line for laptop runs (uses local <c>robottrain</c> Python when supplied, else <c>uv</c>).</summary>
    public static string LaptopCommand(UniteBehaviourRecord b, string runId, string? continueCheckpointPath, string? improveCheckpointPath = null,
        string python = DefaultPython, bool quick = false, bool gpu = false, bool fullCurriculum = false, string? skillSpecPath = null,
        string? localPython = null, bool sandbox = false, double? stepsPerSecond = null, string? algo = null, int? peftRank = null, bool? useAmpStyle = null)
    {
        var resume = continueCheckpointPath is null ? null : Quote(continueCheckpointPath);
        var improve = improveCheckpointPath is null ? null : Quote(improveCheckpointPath);
        var spec = skillSpecPath is null ? null : Quote(skillSpecPath);
        var sandboxGpuIters = sandbox && gpu ? UniteSandbox.SandboxGpuReleaseIters : null;
        var trainerArgs = sandbox
            ? (sandboxGpuIters is { } gpuIters
                ? SandboxGpuReleaseArgs(b, Quote($"../behaviour_runs/{runId}"), gpuIters, improve, spec)
                : SandboxTrainerArgs(b, Quote($"../behaviour_runs/{runId}"), improve, spec))
            : TrainerArgs(b, Quote($"../behaviour_runs/{runId}"), resume, improve, quick, gpu, fullCurriculum, spec, stepsPerSecond, algo, peftRank, useAmpStyle);
        if (!string.IsNullOrWhiteSpace(localPython))
            return $"& {Quote(localPython)} -u unite_train.py {trainerArgs}";
        var with = string.Join(' ', (gpu && (!sandbox || sandboxGpuIters is not null) ? GpuPackages : Packages).Split(' ').Select(p => $"--with {p}"))
                   + (gpu && (!sandbox || sandboxGpuIters is not null) ? $" {GpuIndex}" : "");
        return $"uv run --no-project --python {python} {with} python -u unite_train.py {trainerArgs}";
    }

    /// <summary>Fast hermetic sandbox training schedule (~10–15 s, real ONNX export + real smoke 10-corner eval).</summary>
    public static string SandboxTrainerArgs(UniteBehaviourRecord b, string outDir, string? improveFrom = null, string? skillSpecPath = null) =>
        $"--creature {b.Creature} --skill {b.Skill} --app UNITE --iters 3 --num-envs 8 --steps 32 --cpu --workers 4 --smoke --out {outDir}"
        + (skillSpecPath is not null ? $" --skill-spec {skillSpecPath}" : "")
        + (improveFrom is not null ? $" --resume-from {improveFrom} --curriculum full" : "");

    /// <summary>Opt-in GPU release-tier sandbox training schedule (e.g. 300 iters = 33.4M steps with 40 warmup iters) so posture brains earn ready=true inside the sandbox.</summary>
    public static string SandboxGpuReleaseArgs(UniteBehaviourRecord b, string outDir, int iters, string? improveFrom = null, string? skillSpecPath = null) =>
        $"--backend warp --creature {b.Creature} --skill {b.Skill} --app UNITE --iters {iters} --num-envs {TrainingSchedule.GpuNumEnvs} --steps {TrainingSchedule.GpuStepsPerEnv} --out {outDir}"
        + (improveFrom is null && TrainingSchedule.IsPostureSkill(b.Skill) ? " --reference-warmup 150 --init-std 0.2 --curriculum full --lr 0.0002 --entropy-coef 0.001" : "")
        + (skillSpecPath is not null ? $" --skill-spec {skillSpecPath}" : "")
        + (improveFrom is not null ? $" --resume-from {improveFrom} --curriculum full" : "");

    /// <summary>
    /// The command line that runs <c>scripts/global/unite_pipeline.py</c> from the repo root for any creature/skill
    /// (chunked training with GPU thermal cooldown, best-chunk snapshots, early stop at 10/10 portable, plateau stop).
    /// </summary>
    public static string LaptopPipelineCommand(UniteBehaviourRecord b, string runId, string? improveCheckpointPath = null,
        bool gpu = true, bool fullCurriculum = false, string? skillSpecPath = null, string? localPython = null)
    {
        var device = gpu ? "gpu" : "cpu";
        var resume = improveCheckpointPath is null
            ? ""
            : $" --resume-from {Quote(improveCheckpointPath.Replace("../behaviour_runs/", "unite/behaviour_runs/", StringComparison.Ordinal))}";
        var curr = fullCurriculum || improveCheckpointPath is not null ? " --curriculum full" : "";
        var spec = skillSpecPath is null
            ? ""
            : $" --skill-spec {Quote(skillSpecPath.Replace("../behaviour_runs/", "unite/behaviour_runs/", StringComparison.Ordinal))}";
        var pyExe = string.IsNullOrWhiteSpace(localPython) ? "python" : $"& {Quote(localPython)}";
        return $"{pyExe} -u scripts/global/unite_pipeline.py run --creature {b.Creature} --skill {b.Skill} " +
               $"--run {Quote(runId)} --device {device} --cool-temp 80 --no-publish --no-accept{resume}{curr}{spec}";
    }

    /// <summary>Written to a laptop run folder when Export now starts; its presence marks the folder as exporting.</summary>
    public const string ExportMarker = "export.txt";

    /// <summary>
    /// The command line that turns a stopped laptop run's checkpoint into a brain in the same folder: the trainer's
    /// <c>--export-from</c> (ONNX, 10-environment results, card and sidecar), with no more training.
    /// </summary>
    public static string LaptopExportCommand(UniteBehaviourRecord b, string runId, string python = DefaultPython, string? skillSpecPath = null,
        string? localPython = null)
    {
        var folder = $"../behaviour_runs/{runId}";
        var spec = skillSpecPath is null ? "" : $" --skill-spec {Quote(skillSpecPath)}";
        var args = $"--creature {b.Creature} --skill {b.Skill} --app UNITE --cpu{spec} " +
                   $"--export-from {Quote($"{folder}/checkpoint.pt")} --out {Quote(folder)}";
        if (!string.IsNullOrWhiteSpace(localPython))
            return $"& {Quote(localPython)} -u unite_train.py {args}";
        var with = string.Join(' ', Packages.Split(' ').Select(p => $"--with {p}"));
        return $"uv run --no-project --python {python} {with} python -u unite_train.py {args}";
    }

    /// <summary>
    /// The session Export now turns into a brain: the one Continue would resume on the laptop, while nothing trains.
    /// Cloud runs are not exported early; continue them to the end of the schedule instead.
    /// </summary>
    public static UniteBehaviourSession? ExportSource(IReadOnlyCollection<UniteBehaviourSession> sessions) =>
        sessions.Any(s => s.State == SessionStates.Running) ? null : ContinueSource(sessions, TrainingTargets.Laptop);

    public static double ClampHours(double hours) =>
        double.IsFinite(hours) ? Math.Clamp(hours, MinHours, MaxHours) : 3;

    /// <summary>
    /// The session Continue resumes: the newest one of <paramref name="target"/> that got anywhere, when it stopped or
    /// failed with a checkpoint. A session that failed without a checkpoint (the VM never started, setup failed) is
    /// skipped, so it cannot hide the stopped run before it. A checkpoint lives where it was trained, so a laptop run
    /// continues on the laptop and a cloud run in the cloud.
    /// </summary>
    public static UniteBehaviourSession? ContinueSource(IEnumerable<UniteBehaviourSession> sessions, string target) =>
        sessions
            .Where(s => s.Target == target && !(s.State == SessionStates.Failed && !s.HasCheckpoint))
            .MaxBy(s => s.StartedAt) is { HasCheckpoint: true, State: SessionStates.Stopped or SessionStates.Failed } newest
            ? newest
            : null;

    /// <summary>
    /// Why this behaviour cannot start (or continue) training now, or null when it can. <paramref name="bodyType"/> is the
    /// model's contract kind when known: a skill that does not fit it is refused.
    /// </summary>
    public static string? StartProblem(UniteBehaviourRecord b, IReadOnlyCollection<UniteBehaviourSession> sessions,
        BehaviourTrainRequest request, string? bodyType = null, IEnumerable<UniteSkillDto>? dynamicSkills = null)
    {
        if (b.Retired)
            return $"{b.Title} is retired.";
        if (b.Status == BehaviourStatuses.Complete)
            return $"{b.Title} is Complete (v{b.LatestVersion}). Improve it to train a new version.";
        if (BehaviourSkills.NeedsCode(b.Skill, dynamicSkills))
            return $"{b.Title} needs code first: no trainer reward exists for '{b.Skill}' yet. Generate its reward with AI on Step 2 (or add its plug-in per unite/skills/README.md).";
        if (!BehaviourSkills.Fits(b.Skill, bodyType, dynamicSkills))
            return $"{b.Title} trains '{b.Skill}' ({BehaviourSkills.Label(b.Skill, dynamicSkills)}), which is not a skill for a {bodyType}.";
        if (!TrainingTargets.IsKnown(request.Target))
            return $"Unknown training target '{request.Target}'.";
        if (sessions.FirstOrDefault(s => s.State == SessionStates.Running) is { } running)
            return $"{b.Title} is already training ({running.RunId}, {TrainingTargets.Label(running.Target)}). Stop it first.";
        if (request.Continue && ContinueSource(sessions, request.Target) is null)
            return $"There is no stopped {TrainingTargets.Label(request.Target)} session with a checkpoint to continue.";
        return null;
    }

    private static string Quote(string path) => $"'{path.Replace("'", "''", StringComparison.Ordinal)}'";
}

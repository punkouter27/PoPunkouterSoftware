using System.Globalization;
using System.Text;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Configuration and Cell 1 snippet builder for UNITE v3.0 MuJoCo Warp GPU training on Google Colab
/// (<c>docs/unite/tools/unite_colab_train.ipynb</c>), using monthly Colab Compute Units (L4 / A100) with Google Drive checkpointing.
/// </summary>
public static class ColabTrainingConfig
{
    public const string NotebookUrl =
        "https://colab.research.google.com/github/punkouter27/PoPunkouterSoftware/blob/master/docs/unite/tools/unite_colab_train.ipynb";

    public const string NotebookRepoPath = "docs/unite/tools/unite_colab_train.ipynb";

    public const string GpuL4 = "L4";
    public const string GpuA100 = "A100";

    public const int DefaultIters = 400;
    public const int DefaultNumEnvsL4 = 4096;
    public const int DefaultNumEnvsA100 = 8192;
    public const int DefaultStepsPerEnv = 24;
    public const int DefaultCkptEvery = 25;
    public const string DefaultDriveDir = "/content/drive/MyDrive/unite_runs";

    public static int RecommendedEnvs(string? gpu) =>
        string.Equals(gpu, GpuA100, StringComparison.OrdinalIgnoreCase) ? DefaultNumEnvsA100 : DefaultNumEnvsL4;

    public static long TotalSteps(int iters, int numEnvs, int stepsPerEnv = DefaultStepsPerEnv) =>
        (long)Math.Max(1, iters) * Math.Max(1, numEnvs) * Math.Max(1, stepsPerEnv);

    public static string DefaultRunName(string? behaviourId) =>
        string.IsNullOrWhiteSpace(behaviourId) ? "unite_colab" : $"{behaviourId.Trim()}_colab";

    /// <summary>Builds the Cell 1 configuration block to paste into <c>unite_colab_train.ipynb</c>.</summary>
    public static string BuildParamCell(
        string creature,
        string skill,
        string runName,
        int iters = DefaultIters,
        int numEnvs = DefaultNumEnvsL4,
        int stepsPerEnv = DefaultStepsPerEnv,
        int ckptEvery = DefaultCkptEvery,
        string driveDir = DefaultDriveDir,
        bool autoResume = true)
    {
        var safeCreature = string.IsNullOrWhiteSpace(creature) ? "unitree_r1_a5" : creature.Trim();
        var safeSkill = string.IsNullOrWhiteSpace(skill) ? "stand" : skill.Trim();
        var safeRun = string.IsNullOrWhiteSpace(runName) ? DefaultRunName(safeSkill) : runName.Trim();
        var safeDrive = string.IsNullOrWhiteSpace(driveDir) ? DefaultDriveDir : driveDir.Trim();
        var clampedIters = Math.Clamp(iters, 10, 5000);
        var clampedEnvs = Math.Clamp(numEnvs, 256, 16384);
        var clampedSteps = Math.Clamp(stepsPerEnv, 8, 128);
        var clampedCkpt = Math.Clamp(ckptEvery, 5, 500);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"CREATURE = \"{Escape(safeCreature)}\"");
        sb.AppendLine(CultureInfo.InvariantCulture, $"SKILL = \"{Escape(safeSkill)}\"");
        sb.AppendLine(CultureInfo.InvariantCulture, $"RUN_NAME = \"{Escape(safeRun)}\"");
        sb.AppendLine(CultureInfo.InvariantCulture, $"ITERS = {clampedIters}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"NUM_ENVS = {clampedEnvs}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"STEPS_PER_ENV = {clampedSteps}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"CKPT_EVERY = {clampedCkpt}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"AUTO_RESUME = {(autoResume ? "True" : "False")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"DRIVE_DIR = \"{Escape(safeDrive)}\"");
        return sb.ToString().TrimEnd();
    }

    public static string BuildPublishCommand(string runName, string appName = "PoBoxUnreal")
    {
        var safeRun = string.IsNullOrWhiteSpace(runName) ? "unite_colab" : runName.Trim();
        return $"python docs\\unite\\tools\\brains.py publish <local_drive_path>\\{safeRun}\\policy.onnx --app {appName}";
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Pure, no-I/O builders for local training queue JSON and Google Cloud Spot L4 VM payloads.
/// Shared by the API services and tested directly by the Unit tier.
/// </summary>
public static class TrainingPayloadBuilder
{
    public const string DefaultMachineType = "g2-standard-8";
    public const string DefaultImageFamily = "projects/deeplearning-platform-release/global/images/family/common-cu130-ubuntu-2204";
    public const string GitHubOwner = "punkouter27";

    /// <summary>
    /// Validates the requested job IDs against the server catalog and builds the JSON payload
    /// that <c>run_gpu_queue.ps1</c> reads. Commands always come from the catalog, never the client.
    /// </summary>
    public static (string? Json, string? Summary, string? Error) BuildLocalQueuePayload(
        LocalTrainRequest request,
        IReadOnlyList<GlobalTrainJobDto> catalog)
    {
        if (request.Jobs is null || request.Jobs.Count == 0)
            return (null, null, "Pick at least one training job.");

        var known = catalog
            .Where(j => !string.IsNullOrWhiteSpace(j.Id))
            .ToDictionary(j => j.Id!, StringComparer.Ordinal);

        var resolved = new List<(GlobalTrainJobDto Job, double Hours)>(request.Jobs.Count);
        foreach (var item in request.Jobs)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !known.TryGetValue(item.Id, out var job))
                return (null, null, $"Job '{item.Id}' is not in the training catalog.");

            var hours = ClampHours(item.Hours > 0 ? item.Hours : job.DefaultHours ?? 1);
            resolved.Add((job, hours));
        }

        var name = SafeName(request.Name);
        var coolTemp = Math.Clamp(request.CoolTemp == 0 ? 70 : request.CoolTemp, 40, 95);
        var gapMin = Math.Clamp(request.GapMin, 0, 120);

        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("name", name);
            w.WriteString("created", DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            w.WriteNumber("cool_temp", coolTemp);
            w.WriteNumber("cool_max_wait_min", 20);
            w.WriteNumber("gap_min", gapMin);
            w.WriteBoolean("refresh_after", request.RefreshAfter);
            w.WriteStartArray("jobs");
            foreach (var (job, hours) in resolved)
            {
                w.WriteStartObject();
                w.WriteString("id", job.Id);
                w.WriteString("repo", job.Repo);
                w.WriteString("cwd", job.Cwd);
                w.WriteString("command", job.Command);
                w.WriteBoolean("self_limiting", job.SelfLimiting);
                if (job.StopFile is { Length: > 0 } stop)
                    w.WriteString("stop_file", stop);
                else
                    w.WriteNull("stop_file");
                w.WriteString("device", job.Device);
                w.WriteStartArray("requires");
                foreach (var path in job.Requires)
                    w.WriteStringValue(path);
                w.WriteEndArray();
                w.WriteNumber("hours", hours);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        var totalHours = resolved.Sum(r => r.Hours);
        var summary = $"{resolved.Count} job(s), {totalHours.ToString("0.##", CultureInfo.InvariantCulture)} h";
        return (Encoding.UTF8.GetString(stream.ToArray()), summary, null);
    }

    /// <summary>
    /// Builds the self-contained Linux startup script run on the Spot L4 VM: waits for NVIDIA driver,
    /// installs EGL + uv, clones the repo from GitHub, runs setup + trainer, rsyncs artifacts to GCS
    /// every 5 minutes, writes SUMMARY.txt, and shuts the VM down.
    /// </summary>
    public static string BuildGcpStartupScript(
        GlobalCloudJobDto job,
        string runId,
        double hours,
        string bucketUri,
        string? githubToken,
        bool redactToken)
    {
        var repo = string.IsNullOrWhiteSpace(job.Repo) ? job.Source ?? "" : job.Repo;
        var hoursStr = hours.ToString("0.##", CultureInfo.InvariantCulture);
        var command = (job.Command ?? "").Replace("{hours}", hoursStr, StringComparison.Ordinal);
        var graceMin = job.TimeoutGraceMinutes ?? 25;
        var timeoutSeconds = (int)Math.Ceiling(hours * 3600) + graceMin * 60;
        var artifacts = job.Artifacts is { Count: > 0 } list ? string.Join(' ', list) : "";
        var cloneUrl = !string.IsNullOrWhiteSpace(githubToken) && !redactToken
            ? $"https://x-access-token:{githubToken}@github.com/{GitHubOwner}/{repo}.git"
            : $"https://github.com/{GitHubOwner}/{repo}.git";

        return $$"""
            #!/usr/bin/env bash
            set -uo pipefail
            export PATH="$HOME/.local/bin:/usr/local/bin:$PATH"
            export MUJOCO_GL=egl
            export PYOPENGL_PLATFORM=egl
            export WARP_CACHE_PATH="/opt/po/cache/warp"
            export PYTHONUNBUFFERED=1

            WORKDIR="/opt/po/jobs/{{runId}}"
            mkdir -p "$WORKDIR" "$WARP_CACHE_PATH"
            PROGRESS="$WORKDIR/progress.log"
            LOG="$WORKDIR/train.log"
            BUCKET_URI="{{bucketUri}}"
            START_EPOCH=$(date +%s)
            STARTED=$(date -u +%Y-%m-%dT%H:%M:%SZ)

            log() { printf '[%s] %s\n' "$(date -u +%H:%M:%S)" "$*" | tee -a "$PROGRESS"; }

            for _ in $(seq 1 60); do
              command -v nvidia-smi >/dev/null 2>&1 && break
              sleep 10
            done
            log "GPU: $(nvidia-smi --query-gpu=name,driver_version,memory.total --format=csv,noheader 2>/dev/null | head -n1)"

            apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq \
              libegl1 libgl1 libglib2.0-0 libegl1-mesa-dev libgles2-mesa-dev git curl rsync >/dev/null 2>&1
            if ! command -v uv >/dev/null 2>&1; then
              curl -LsSf https://astral.sh/uv/install.sh | sh
              export PATH="$HOME/.local/bin:$PATH"
            fi

            log "Cloning {{repo}} from GitHub"
            git clone --depth 1 {{ShellQuote(cloneUrl)}} "$WORKDIR/repo" >>"$LOG" 2>&1
            CLONE_RC=$?
            if [ "$CLONE_RC" -ne 0 ]; then
              log "git clone failed ($CLONE_RC)"
              gcloud storage cp --quiet "$PROGRESS" "$BUCKET_URI/progress.log" >/dev/null 2>&1 || true
              sudo shutdown -h +1 >/dev/null 2>&1
              exit "$CLONE_RC"
            fi

            sync_once() {
              for rel in {{artifacts}}; do
                [ -e "$WORKDIR/repo/$rel" ] || continue
                gcloud storage rsync --recursive --quiet "$WORKDIR/repo/$rel" "$BUCKET_URI/$rel" >/dev/null 2>&1 || true
              done
              gcloud storage cp --quiet "$PROGRESS" "$BUCKET_URI/progress.log" >/dev/null 2>&1 || true
              [ -f "$LOG" ] && gcloud storage cp --quiet "$LOG" "$BUCKET_URI/runner.log" >/dev/null 2>&1 || true
            }

            ( while :; do sleep 300; sync_once; done ) &
            SYNC_PID=$!
            trap 'kill $SYNC_PID 2>/dev/null || true' EXIT

            cd "$WORKDIR/repo/{{job.Cwd}}" || { log "cwd {{job.Cwd}} missing"; sync_once; sudo shutdown -h +1; exit 90; }

            if [ -n {{ShellQuote(job.Setup ?? "")}} ]; then
              log "Running setup"
              bash -lc {{ShellQuote(job.Setup ?? "")}} >>"$LOG" 2>&1
            fi

            log "Starting trainer ({{job.Id}}, budget {{hoursStr}}h)"
            timeout -s INT -k 180 {{timeoutSeconds}} bash -lc {{ShellQuote(command)}} >>"$LOG" 2>&1
            RC=$?

            kill $SYNC_PID 2>/dev/null || true
            sync_once
            SECONDS_RAN=$(( $(date +%s) - START_EPOCH ))
            {
              echo "job       : {{job.Id}}"
              echo "run       : {{runId}}"
              echo "repo      : {{repo}} ({{job.Cwd}})"
              echo "exit code : $RC"
              echo "started   : $STARTED"
              echo "ended     : $(date -u +%Y-%m-%dT%H:%M:%SZ)"
              echo "seconds   : $SECONDS_RAN"
              echo "bucket    : $BUCKET_URI"
            } > "$WORKDIR/SUMMARY.txt"
            gcloud storage cp --quiet "$WORKDIR/SUMMARY.txt" "$BUCKET_URI/SUMMARY.txt" >/dev/null 2>&1 || true
            log "Finished (exit $RC) after ${SECONDS_RAN}s — shutting down VM"
            sudo shutdown -h +1 >/dev/null 2>&1
            """;
    }

    public static string BuildCreateInstanceJson(
        string zone,
        string instanceName,
        string startupScript,
        int maxRunDurationSeconds)
    {
        var payload = new JsonObject
        {
            ["name"] = instanceName,
            ["machineType"] = $"zones/{zone}/machineTypes/{DefaultMachineType}",
            ["disks"] = new JsonArray
            {
                new JsonObject
                {
                    ["boot"] = true,
                    ["autoDelete"] = true,
                    ["initializeParams"] = new JsonObject
                    {
                        ["sourceImage"] = DefaultImageFamily,
                        ["diskSizeGb"] = "150",
                        ["diskType"] = $"zones/{zone}/diskTypes/pd-balanced",
                    },
                },
            },
            ["guestAccelerators"] = new JsonArray
            {
                new JsonObject
                {
                    ["acceleratorType"] = $"zones/{zone}/acceleratorTypes/nvidia-l4",
                    ["acceleratorCount"] = 1,
                },
            },
            ["networkInterfaces"] = new JsonArray
            {
                new JsonObject
                {
                    ["network"] = "global/networks/default",
                    ["accessConfigs"] = new JsonArray
                    {
                        new JsonObject { ["name"] = "External NAT", ["type"] = "ONE_TO_ONE_NAT" },
                    },
                },
            },
            ["scheduling"] = new JsonObject
            {
                ["onHostMaintenance"] = "TERMINATE",
                ["automaticRestart"] = false,
                ["provisioningModel"] = "SPOT",
                ["instanceTerminationAction"] = "STOP",
                ["maxRunDuration"] = new JsonObject { ["seconds"] = maxRunDurationSeconds.ToString(CultureInfo.InvariantCulture) },
            },
            ["serviceAccounts"] = new JsonArray
            {
                new JsonObject
                {
                    ["email"] = "default",
                    ["scopes"] = new JsonArray { "https://www.googleapis.com/auth/devstorage.read_write" },
                },
            },
            ["metadata"] = new JsonObject
            {
                ["items"] = new JsonArray
                {
                    new JsonObject { ["key"] = "install-nvidia-driver", ["value"] = "True" },
                    new JsonObject { ["key"] = "startup-script", ["value"] = startupScript },
                },
            },
            ["labels"] = new JsonObject
            {
                ["app"] = "popunkoutersoftware",
                ["purpose"] = "rl-training",
            },
        };

        return payload.ToJsonString();
    }

    public static double ClampHours(double hours) =>
        Math.Clamp(double.IsNaN(hours) || double.IsInfinity(hours) ? 1 : hours, 0.1, 24.0);

    public static string SafeName(string? name)
    {
        var clean = new string((name ?? "").Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        return clean.Length == 0 ? "tonight" : clean[..Math.Min(40, clean.Length)];
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoPunkouterSoftware.Shared;

namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// Pure, no-I/O builders for local training queue JSON and Google Cloud Spot VM (CPU or GPU) payloads.
/// Shared by the API services and tested directly by the Unit tier.
/// </summary>
public static class TrainingPayloadBuilder
{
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
    /// Builds the self-contained Linux startup script a training VM runs once at boot: (GPU only) waits for the
    /// NVIDIA driver, installs EGL + uv, clones the job's public GitHub repo plus its <c>extra_repos</c> side by
    /// side, runs setup then the trainer under a hard time limit, rsyncs the artifact folders to Cloud Storage every
    /// 5 minutes, writes SUMMARY.txt, and deletes its own VM (falling back to a shutdown).
    /// </summary>
    public static string BuildGcpStartupScript(GlobalCloudJobDto job, string runId, double hours, string bucketUri)
    {
        var repo = RepoName(job);
        var gpu = IsGpu(job);
        var device = gpu ? "gpu" : "cpu";
        var hoursStr = hours.ToString("0.##", CultureInfo.InvariantCulture);
        var command = ExpandCommand(job.Command, runId, hours);
        var setup = ExpandCommand(job.Setup, runId, hours);
        var graceMin = job.TimeoutGraceMinutes ?? 25;
        var timeoutSeconds = (int)Math.Ceiling(hours * 3600) + graceMin * 60;
        var artifacts = job.Artifacts is { Count: > 0 } list ? string.Join(' ', list.Select(ShellQuote)) : "";
        var cwd = string.IsNullOrWhiteSpace(job.Cwd) ? "." : job.Cwd;

        var extraClones = new StringBuilder();
        foreach (var extra in ExtraRepoNames(job, repo))
        {
            extraClones.Append(CultureInfo.InvariantCulture, $"log \"Cloning {extra} beside it\"\n");
            extraClones.Append(CultureInfo.InvariantCulture,
                $"git clone --depth 1 {ShellQuote($"https://github.com/{GitHubOwner}/{extra}.git")} \"$WORKDIR/{extra}\" >>\"$LOG\" 2>&1 || finish 91 \"git clone {extra} failed\"\n");
        }

        var deviceCheck = gpu
            ? "for _ in $(seq 1 60); do\n  command -v nvidia-smi >/dev/null 2>&1 && break\n  sleep 10\ndone\n"
              + "log \"GPU: $(nvidia-smi --query-gpu=name,driver_version,memory.total --format=csv,noheader 2>/dev/null | head -n1)\"\n"
            : "log \"CPU: $(nproc) vCPU, $(free -g | awk '/Mem:/{print $2}') GB RAM\"\n";

        var script = new StringBuilder();
        script.Append(CultureInfo.InvariantCulture, $$"""
            #!/usr/bin/env bash
            # Po RL cloud job {{job.Id}} ({{device}}), run {{runId}}. Written by PoPunkouterSoftware.
            set -uo pipefail
            export HOME=/root
            export PATH="$HOME/.local/bin:/usr/local/bin:/snap/bin:$PATH"
            export MUJOCO_GL=egl
            export PYOPENGL_PLATFORM=egl
            export WARP_CACHE_PATH="/opt/po/cache/warp"
            export PYTHONUNBUFFERED=1

            WORKDIR="/opt/po/jobs/"{{ShellQuote(runId)}}
            mkdir -p "$WORKDIR" "$WARP_CACHE_PATH"
            PROGRESS="$WORKDIR/progress.log"
            LOG="$WORKDIR/train.log"
            BUCKET_URI={{ShellQuote(bucketUri)}}
            START_EPOCH=$(date +%s)
            STARTED=$(date -u +%Y-%m-%dT%H:%M:%SZ)
            md() { curl -sf -H 'Metadata-Flavor: Google' "http://metadata.google.internal/computeMetadata/v1/instance/$1"; }
            VM_NAME=$(md name)
            VM_ZONE=$(md zone | awk -F/ '{print $NF}')
            SYNC_PID=""

            log() { printf '[%s] %s\n' "$(date -u +%H:%M:%S)" "$*" | tee -a "$PROGRESS"; }

            sync_once() {
              for rel in {{artifacts}}; do
                [ -e "$WORKDIR/{{repo}}/$rel" ] || continue
                gcloud storage rsync --recursive --quiet "$WORKDIR/{{repo}}/$rel" "$BUCKET_URI/$rel" >/dev/null 2>&1 || true
              done
              gcloud storage cp --quiet "$PROGRESS" "$BUCKET_URI/progress.log" >/dev/null 2>&1 || true
              [ -f "$LOG" ] && gcloud storage cp --quiet "$LOG" "$BUCKET_URI/train.log" >/dev/null 2>&1 || true
            }

            self_delete() {
              gcloud compute instances delete "$VM_NAME" --zone "$VM_ZONE" --quiet >/dev/null 2>&1 || shutdown -h now
            }

            finish() {
              local rc="$1"; shift
              [ -n "$SYNC_PID" ] && kill "$SYNC_PID" 2>/dev/null
              log "$* (exit $rc)"
              sync_once
              {
                echo "job       : {{job.Id}}"
                echo "run       : {{runId}}"
                echo "repo      : {{repo}} ({{cwd}})"
                echo "device    : {{device}} on $VM_NAME ($VM_ZONE)"
                echo "exit code : $rc"
                echo "result    : $*"
                echo "started   : $STARTED"
                echo "ended     : $(date -u +%Y-%m-%dT%H:%M:%SZ)"
                echo "seconds   : $(( $(date +%s) - START_EPOCH ))"
                echo "bucket    : $BUCKET_URI"
              } > "$WORKDIR/SUMMARY.txt"
              gcloud storage cp --quiet "$WORKDIR/SUMMARY.txt" "$BUCKET_URI/SUMMARY.txt" >/dev/null 2>&1 || true
              self_delete
              exit "$rc"
            }

            # Runs once: a VM booted again after its run ended must not train on top of it.
            if gcloud storage ls "$BUCKET_URI/SUMMARY.txt" >/dev/null 2>&1; then
              self_delete
              exit 0
            fi

            """);
        script.Append(deviceCheck);
        script.Append(CultureInfo.InvariantCulture, $$"""

            apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq \
              libegl1 libgl1 libglib2.0-0 libegl1-mesa-dev libgles2-mesa-dev git curl rsync >/dev/null 2>&1
            UV_VERSION="0.9.5"
            if ! command -v uv >/dev/null 2>&1; then
              curl --proto '=https' --tlsv1.2 -LsSf "https://github.com/astral-sh/uv/releases/download/${UV_VERSION}/uv-installer.sh" | sh >/dev/null 2>&1
              export PATH="$HOME/.local/bin:$PATH"
            fi
            command -v uv >/dev/null 2>&1 || finish 92 "uv install failed"

            log "Cloning {{repo}} from GitHub"
            git clone --depth 1 {{ShellQuote($"https://github.com/{GitHubOwner}/{repo}.git")}} "$WORKDIR/{{repo}}" >>"$LOG" 2>&1 || finish 91 "git clone {{repo}} failed"

            """);
        script.Append(extraClones);
        script.Append(CultureInfo.InvariantCulture, $$"""
            log "{{repo}} at $(git -C "$WORKDIR/{{repo}}" rev-parse --short HEAD)"

            ( while :; do sleep 300; sync_once; done ) &
            SYNC_PID=$!

            cd "$WORKDIR/{{repo}}/"{{ShellQuote(cwd)}} || finish 90 "cwd missing"

            if [ -n {{ShellQuote(setup)}} ]; then
              log "Running setup"
              bash -lc {{ShellQuote(setup)}} >>"$LOG" 2>&1 || finish 93 "setup failed"
            fi

            log "Starting trainer ({{job.Id}}, budget {{hoursStr}}h)"
            # timeout runs the trainer in its own process group and relays a signal it receives to that group, so
            # SIGINT to it reaches the trainer (UNITE trainers stop after the iteration and save a checkpoint).
            timeout -s INT -k 180 {{timeoutSeconds}} bash -lc {{ShellQuote(command)}} >>"$LOG" 2>&1 &
            TRAINER=$!
            OWNER_STOP=0
            while kill -0 "$TRAINER" 2>/dev/null; do
              if [ "$OWNER_STOP" -eq 0 ] && gcloud storage ls "$BUCKET_URI/STOP" >/dev/null 2>&1; then
                log "STOP marker from the owner: stopping after the current iteration"
                OWNER_STOP=1
                kill -INT "$TRAINER" 2>/dev/null
                gcloud storage rm --quiet "$BUCKET_URI/STOP" >/dev/null 2>&1 || true
              fi
              sleep 20
            done
            wait "$TRAINER"
            RC=$?
            if [ "$OWNER_STOP" -eq 1 ] && [ "$RC" -eq 0 ]; then finish 0 "stopped by the owner"; fi
            if [ "$RC" -eq 0 ]; then finish 0 "finished"; fi
            if [ "$RC" -eq 124 ]; then finish 0 "stopped at the time limit"; fi
            finish "$RC" "trainer failed"

            """);
        return script.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// The Compute Engine <c>instances.insert</c> body for one training run: a Spot VM of the profile's machine
    /// type that is deleted (not stopped) on reclaim or when <paramref name="maxRunDurationSeconds"/> runs out, so
    /// nothing keeps billing. GPU profiles use accelerator-optimised machine types (g2 = 1x L4), whose GPU comes
    /// with the machine type, plus the driver-install metadata.
    /// </summary>
    public static string BuildCreateInstanceJson(
        string zone,
        string instanceName,
        string machineType,
        GlobalCloudProfileDto profile,
        GlobalCloudJobDto job,
        string runId,
        string startupScript,
        int maxRunDurationSeconds)
    {
        var gpu = IsGpu(job);
        var family = profile.ImageFamilies.FirstOrDefault() ?? (gpu ? "common-cu129-ubuntu-2204-nvidia-580" : "ubuntu-2204-lts");
        var imageProject = profile.ImageProject ?? (gpu ? "deeplearning-platform-release" : "ubuntu-os-cloud");
        var diskGb = new string((profile.BootDiskSize ?? "").Where(char.IsAsciiDigit).ToArray());

        var metadata = new JsonArray { new JsonObject { ["key"] = "startup-script", ["value"] = startupScript } };
        if (gpu)
            metadata.Add(new JsonObject { ["key"] = "install-nvidia-driver", ["value"] = "True" });

        var scheduling = new JsonObject
        {
            ["automaticRestart"] = false,
            ["provisioningModel"] = "SPOT",
            ["instanceTerminationAction"] = "DELETE",
            ["maxRunDuration"] = new JsonObject { ["seconds"] = maxRunDurationSeconds.ToString(CultureInfo.InvariantCulture) },
        };
        if (gpu)
            scheduling["onHostMaintenance"] = "TERMINATE";

        var payload = new JsonObject
        {
            ["name"] = instanceName,
            ["machineType"] = $"zones/{zone}/machineTypes/{machineType}",
            ["disks"] = new JsonArray
            {
                new JsonObject
                {
                    ["boot"] = true,
                    ["autoDelete"] = true,
                    ["initializeParams"] = new JsonObject
                    {
                        ["sourceImage"] = $"projects/{imageProject}/global/images/family/{family}",
                        ["diskSizeGb"] = diskGb.Length > 0 ? diskGb : (gpu ? "150" : "50"),
                        ["diskType"] = $"zones/{zone}/diskTypes/pd-balanced",
                    },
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
            ["scheduling"] = scheduling,
            ["serviceAccounts"] = new JsonArray
            {
                new JsonObject
                {
                    ["email"] = "default",
                    // Least-privilege OAuth scopes: bucket artifacts, self-delete VM, and logs (never broad cloud-platform).
                    ["scopes"] = new JsonArray
                    {
                        "https://www.googleapis.com/auth/devstorage.read_write",
                        "https://www.googleapis.com/auth/compute",
                        "https://www.googleapis.com/auth/logging.write",
                    },
                },
            },
            ["metadata"] = new JsonObject { ["items"] = metadata },
            ["labels"] = new JsonObject
            {
                ["app"] = "popunkoutersoftware",
                ["purpose"] = "rl-training",
                ["po-device"] = gpu ? "gpu" : "cpu",
                ["po-job"] = LabelValue(job.Id),
                ["po-run"] = LabelValue(runId),
            },
        };

        return payload.ToJsonString();
    }

    /// <summary>
    /// A Compute Engine operation's state: done, its first error (message and code) when it failed, and the URL to poll.
    /// Malformed JSON reads as "not done, nothing to poll", so the caller stops waiting.
    /// </summary>
    public static (bool Done, string? Error, string? Code, string? SelfLink) ReadOperation(string json)
    {
        try
        {
            var op = System.Text.Json.Nodes.JsonNode.Parse(json);
            var done = op?["status"]?.GetValue<string>() == "DONE";
            var first = op?["error"]?["errors"]?[0];
            var error = first?["message"]?.GetValue<string>() ?? (first is null ? null : "operation failed");
            return (done, error, first?["code"]?.GetValue<string>(), op?["selfLink"]?.GetValue<string>());
        }
        catch (System.Text.Json.JsonException)
        {
            return (false, null, null, null);
        }
    }

    /// <summary>A project-wide limit, the same in every zone: trying the next zone would only fail again.</summary>
    public static bool IsQuotaError(string? code) =>
        code is "QUOTA_EXCEEDED" or "QUOTA_LIMIT" || (code?.StartsWith("QUOTA", StringComparison.Ordinal) ?? false);

    /// <summary>A VM name for one run: lowercase, starts with a letter, at most 63 characters.</summary>
    public static string InstanceName(GlobalCloudJobDto job, DateTimeOffset now)
    {
        var stem = LabelValue(job.Id).Replace('_', '-');
        stem = stem[..Math.Min(stem.Length, 40)].Trim('-');
        return $"po-rl-{stem}-{now.ToString("yyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
    }

    public static bool IsGpu(GlobalCloudJobDto job) =>
        !string.Equals(job.Device, "cpu", StringComparison.OrdinalIgnoreCase);

    /// <summary>The trainer command with <c>{hours}</c>, <c>{minutes}</c> and <c>{run_id}</c> filled in.</summary>
    public static string ExpandCommand(string? command, string runId, double hours) =>
        (command ?? "")
            .Replace("{hours}", hours.ToString("0.##", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{minutes}", ((int)Math.Floor(hours * 60)).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{run_id}", runId, StringComparison.Ordinal);

    /// <summary>A Compute Engine label value: lowercase letters, digits, <c>_</c> and <c>-</c>, at most 63.</summary>
    public static string LabelValue(string value)
    {
        var clean = new string(value.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '-').ToArray());
        return clean[..Math.Min(63, clean.Length)];
    }

    private static string RepoName(GlobalCloudJobDto job) =>
        SafeRepo(string.IsNullOrWhiteSpace(job.Repo) ? job.Source ?? "" : job.Repo);

    private static IEnumerable<string> ExtraRepoNames(GlobalCloudJobDto job, string mainRepo) =>
        (job.ExtraRepos ?? [])
            .Select(e => SafeRepo(e.Replace('\\', '/').Split('/')[0]))
            .Where(r => r.Length > 0 && !string.Equals(r, mainRepo, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal);

    private static string SafeRepo(string name) =>
        new(name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());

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

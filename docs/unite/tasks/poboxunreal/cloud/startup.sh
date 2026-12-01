#!/bin/bash
# Runs once, as root, when a PoBoxUnreal training VM boots (cloud-train.ps1 passes it as the startup script).
# It unpacks the bundle the launcher uploaded (the task folder docs/unite/tasks/poboxunreal + the pinned UNITE inputs +
# the app's lock/world/header/data, placed at the same relative paths as on the laptop, so contract.py's lock check runs
# unchanged), runs ppo.py with the
# launcher's arguments (--resume: a reclaimed Spot VM continues from checkpoint.pt), copies the run folder and the log
# to the bucket every 5 minutes, and deletes the VM when training ends, however it ends.
set -u
export HOME=/root
md() { curl -sf -H 'Metadata-Flavor: Google' "http://metadata.google.internal/computeMetadata/v1/instance/$1"; }

JOB=$(md attributes/po-job)
BUCKET=$(md attributes/po-bucket)
RUN=$(md attributes/po-run)
SMOKE=$(md attributes/po-smoke || true)
NAME=$(md name)
ZONE=$(md zone | awk -F/ '{print $NF}')
GS="gs://$BUCKET/jobs/$JOB"
WORK=/opt/po
TASK=$WORK/PoPunkouterSoftware/docs/unite/tasks/poboxunreal
RUNDIR=$TASK/runs/$RUN
LOG=$WORK/train.log
mkdir -p $WORK /var/po
cd $WORK

status() {
    printf '{"state":"%s","exit":%s,"vm":"%s","zone":"%s","time":"%s"}\n' "$1" "${2:-null}" "$NAME" "$ZONE" \
        "$(date -u +%FT%TZ)" >$WORK/status.json
    gcloud storage cp -q $WORK/status.json "$GS/status.json" >/dev/null 2>&1
}
sync_out() {
    [ -d "$RUNDIR" ] && gcloud storage rsync -r -q "$RUNDIR" "$GS/run" >/dev/null 2>&1
    gcloud storage cp -q "$LOG" "$GS/train.log" >/dev/null 2>&1
}
finish() {
    sync_out
    status "$1" "$2"
    touch /var/po/done
    gcloud compute instances delete "$NAME" --zone "$ZONE" --quiet
    shutdown -h now
}

exec >>"$LOG" 2>&1
echo "== $(date -u +%FT%TZ) job $JOB on $NAME ($ZONE), $(nproc) vCPU"
status setup

echo "== unpacking the bundle"
gcloud storage cp -q "$GS/bundle.tar.gz" $WORK/bundle.tar.gz || finish "failed: no bundle" 1
tar -xzf $WORK/bundle.tar.gz -C $WORK || finish "failed: bundle did not unpack" 1
# a resumed job: the run folder (checkpoint.pt, train_log.csv) from the bucket
if gcloud storage ls "$GS/run/" >/dev/null 2>&1; then
    mkdir -p "$RUNDIR" && gcloud storage rsync -r -q "$GS/run" "$RUNDIR"
    echo "== resuming from the bucket's run folder: $(ls "$RUNDIR" | tr '\n' ' ')"
fi

echo "== Python environment (uv, pinned versions from requirements.txt)"
curl -LsSf https://astral.sh/uv/install.sh | sh
export PATH="/root/.local/bin:$PATH"
cd $TASK
WITH=()
while read -r req; do [ -n "$req" ] && [ "${req:0:1}" != "#" ] && WITH+=(--with "$req"); done <requirements.txt
UVPY=(uv run --no-project --python 3.12 "${WITH[@]}" python)
"${UVPY[@]}" contract.py --check || finish "failed: contract lock check (R26)" 1

mapfile -t ARGS < <(md attributes/po-args)
export POBOX_SKILL="$(md attributes/po-skill || echo footwork)"   # contract.py picks the skill (and its command ranges)
echo "== skill $POBOX_SKILL"
status training
( while sleep 300; do sync_out; done ) &
if [ -n "$SMOKE" ]; then
    echo "== smoke: a 2-minute run, then the round trip"
    PYTHONUNBUFFERED=1 "${UVPY[@]}" ppo.py --run "$RUN" --minutes 2 --resume --save-every 5
    CODE=$?
else
    echo "== ppo.py ${ARGS[*]}"
    PYTHONUNBUFFERED=1 "${UVPY[@]}" ppo.py --run "$RUN" --resume --allow-long "${ARGS[@]}"
    CODE=$?
fi
echo "== $(date -u +%FT%TZ) ppo.py exited $CODE"
[ $CODE -eq 0 ] && finish finished 0
finish "failed: ppo.py exited $CODE" $CODE

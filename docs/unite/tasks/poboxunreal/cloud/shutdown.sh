#!/bin/bash
# The VM's shutdown script: when Google takes the Spot VM back, the -Hours cap is reached, or `cloud-train.ps1 stop`
# deletes it, there are about 30 s left. Save the run folder (checkpoint.pt is at most --save-every iterations old) and
# the log, and mark the job "interrupted" so `cloud-train.ps1 start -Resume <job>` continues it. No-op after a finish.
[ -f /var/po/done ] && exit 0
md() { curl -sf -H 'Metadata-Flavor: Google' "http://metadata.google.internal/computeMetadata/v1/instance/$1"; }
GS="gs://$(md attributes/po-bucket)/jobs/$(md attributes/po-job)"
RUNDIR="/opt/po/PoPunkouterSoftware/docs/unite/tasks/poboxunreal/runs/$(md attributes/po-run)"
[ -d "$RUNDIR" ] && timeout 20 gcloud storage rsync -r -q "$RUNDIR" "$GS/run"
timeout 5 gcloud storage cp -q /opt/po/train.log "$GS/train.log"
printf '{"state":"interrupted","exit":null,"vm":"%s","time":"%s"}\n' "$(md name)" "$(date -u +%FT%TZ)" >/tmp/status.json
timeout 5 gcloud storage cp -q /tmp/status.json "$GS/status.json"

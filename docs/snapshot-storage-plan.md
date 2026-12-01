# Plan: GLOBAL snapshots out of git

Status: proposed (2026-12-01). Nothing here is built yet.

## Today
`scripts/global/refresh_and_push.ps1` crawls the fleet on the owner's PC, writes `src/PoPunkouterSoftware.Api/App_Data/global/` (about 13 MB, ~120 files) and pushes a "Refresh GLOBAL snapshot" commit. Every refresh therefore:
- runs the full workflow: restore, build, Unit, Integration, publish and deploy, about 5–6 minutes of Actions time for data only (e.g. `d840ee6`: 118 files, +28k/−14k lines);
- restarts the F1 App Service to serve new JSON;
- adds megabytes of churn to git history that nobody reads as code.

## Proposal
1. **Storage.** One private blob container `global-snapshot` in the PoShared storage account (the only shared Azure resource). One immutable prefix per refresh (`2026-12-01T0702Z/…`), plus `latest.json` naming the current prefix.
2. **Write.** `refresh_and_push.ps1` uploads the folder with `az storage blob upload-batch` (signed-in owner, no keys in the repo), then updates `latest.json` last, so readers never see a half-written set.
3. **Read.** `GlobalDataStore` gets an `IGlobalSnapshotSource`: `BlobSnapshotSource` (managed identity, reads `latest.json`, caches the files in memory with an ETag check every 5 min) in Production; `FileSnapshotSource` (today's `App_Data/global`) in Development and tests, so E2E and Integration stay offline.
4. **/diag.** One cheap row: `latest.json` age (HEAD request, cached 60 s); "Off" when the source is the file folder.
5. **Cut-over.** Ship the reader with the file fallback first; then switch the refresh script; then stop committing `App_Data/global` (keep a small fixture under `tests/fixtures/global/` for the tests that read it today).

## Costs and risks
- Blob storage for ~13 MB per refresh: pennies a month; add a lifecycle rule that deletes prefixes older than 30 days.
- The site now depends on storage being reachable. The in-memory copy keeps serving the last good set when it isn't, and /diag shows the age.
- Needs a role assignment (Storage Blob Data Reader for the web app's managed identity, Contributor for the owner). That is a PoShared change and needs the owner's go-ahead.

## Cheaper interim (not done)
Add `src/PoPunkouterSoftware.Api/App_Data/global/**` to `paths-ignore` in `deploy.yml`. The deploy would then skip snapshot-only commits, but the live site would keep showing the last deployed snapshot until the next code change, which is why this plan prefers the blob reader.

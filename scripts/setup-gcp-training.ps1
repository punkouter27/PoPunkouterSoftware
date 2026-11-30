<#
.SYNOPSIS
  One-time setup so PoPunkouterSoftware (hosted in Azure) can launch Spot RL training VMs
  (CPU now, GPU once quota exists) on the owner's Google Cloud project.

.DESCRIPTION
  1. Enables the Compute Engine and Cloud Storage APIs on the GCP project.
  2. Creates a dedicated service account (po-rl-trainer) with Compute Instance Admin,
     Service Account User (to attach the default compute account to the VMs it creates), and
     Storage Admin roles.
  3. Generates a JSON key into a temporary file, uploads it to Azure Key Vault
     (kv-poshared2) as PoPunkouterSoftware--Gcp--ServiceAccountJson (and stores
     PoPunkouterSoftware--Gcp--ProjectId), then immediately deletes the local key file.
  Running locally, the web app does not need this: it uses `gcloud auth login`.
  Re-running creates another key; old keys can be listed and deleted with
  gcloud iam service-accounts keys list --iam-account po-rl-trainer@<project>.iam.gserviceaccount.com

.EXAMPLE
  pwsh ./scripts/setup-gcp-training.ps1
#>
param(
    [string]$ProjectId = 'po-rl-training-7106',
    [string]$VaultName = 'kv-poshared2',
    [string]$AccountName = 'po-rl-trainer'
)

$ErrorActionPreference = 'Stop'
$saEmail = "$AccountName@$ProjectId.iam.gserviceaccount.com"

$gcloud = (Get-Command gcloud -ErrorAction SilentlyContinue)?.Source
if (-not $gcloud) { $gcloud = Join-Path $env:LOCALAPPDATA 'Google/Cloud SDK/google-cloud-sdk/bin/gcloud.cmd' }
if (-not (Test-Path $gcloud)) { throw 'Google Cloud CLI not found: winget install Google.CloudSDK, then gcloud auth login' }

function Invoke-GCloud {
    & $gcloud @args
    if ($LASTEXITCODE) { throw "gcloud $($args -join ' ') failed ($LASTEXITCODE)" }
}

Write-Host "1/4 Enabling Compute Engine and Storage APIs on $ProjectId..."
Invoke-GCloud services enable compute.googleapis.com storage.googleapis.com --project $ProjectId

Write-Host "2/4 Ensuring service account $saEmail..."
$existing = & $gcloud iam service-accounts list --project $ProjectId --filter "email=$saEmail" --format "value(email)"
if (-not $existing) {
    Invoke-GCloud iam service-accounts create $AccountName `
        --project $ProjectId `
        --display-name "PoPunkouterSoftware RL Cloud Trainer"
}

foreach ($role in @('roles/compute.instanceAdmin.v1', 'roles/iam.serviceAccountUser', 'roles/storage.admin')) {
    Invoke-GCloud projects add-iam-policy-binding $ProjectId `
        --member "serviceAccount:$saEmail" `
        --role $role `
        --condition None `
        --quiet | Out-Null
}

$tmpKey = Join-Path ([System.IO.Path]::GetTempPath()) "po-gcp-sa-$([guid]::NewGuid().ToString('N')).json"
try {
    Write-Host "3/4 Creating temporary JSON key and uploading to Key Vault $VaultName..."
    Invoke-GCloud iam service-accounts keys create $tmpKey --iam-account $saEmail --project $ProjectId
    az keyvault secret set --vault-name $VaultName --name "PoPunkouterSoftware--Gcp--ServiceAccountJson" --file $tmpKey --output none
    if ($LASTEXITCODE) { throw 'storing the key in Key Vault failed' }
    az keyvault secret set --vault-name $VaultName --name "PoPunkouterSoftware--Gcp--ProjectId" --value $ProjectId --output none
    if ($LASTEXITCODE) { throw 'storing the project id in Key Vault failed' }
}
finally {
    if (Test-Path $tmpKey) {
        Remove-Item -LiteralPath $tmpKey -Force
    }
}

Write-Host "4/4 Done. Restart app-popunkoutersoftware2 so it reloads Key Vault, then use 'Train in cloud' on /global/queue."

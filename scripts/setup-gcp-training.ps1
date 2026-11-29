<#
.SYNOPSIS
  One-time setup so PoPunkouterSoftware (hosted in Azure or local) can launch Spot L4 RL
  training VMs on your Google Cloud project using your free Google Cloud credits.

.DESCRIPTION
  1. Enables Compute Engine and Cloud Storage APIs on the GCP project.
  2. Creates a dedicated service account (po-rl-trainer) with Compute Instance Admin,
     Service Account User, and Storage Admin roles.
  3. Generates a JSON key into a temporary file, uploads it to Azure Key Vault
     (kv-poshared2) as PoPunkouterSoftware--Gcp--ServiceAccountJson (and stores
     PoPunkouterSoftware--Gcp--ProjectId), then immediately deletes the local key file.

.EXAMPLE
  pwsh ./scripts/setup-gcp-training.ps1 -ProjectId poredomedia-publishing
#>
param(
    [string]$ProjectId = 'poredomedia-publishing',
    [string]$VaultName = 'kv-poshared2',
    [string]$AccountName = 'po-rl-trainer'
)

$ErrorActionPreference = 'Stop'
$saEmail = "$AccountName@$ProjectId.iam.gserviceaccount.com"

Write-Host "1/4 Enabling Compute Engine and Storage APIs on $ProjectId..."
gcloud services enable compute.googleapis.com storage.googleapis.com --project $ProjectId

Write-Host "2/4 Ensuring service account $saEmail..."
$existing = gcloud iam service-accounts list --project $ProjectId --filter "email=$saEmail" --format "value(email)"
if (-not $existing) {
    gcloud iam service-accounts create $AccountName `
        --project $ProjectId `
        --display-name "PoPunkouterSoftware RL Cloud Trainer"
}

foreach ($role in @('roles/compute.instanceAdmin.v1', 'roles/iam.serviceAccountUser', 'roles/storage.admin')) {
    gcloud projects add-iam-policy-binding $ProjectId `
        --member "serviceAccount:$saEmail" `
        --role $role `
        --quiet | Out-Null
}

$tmpKey = Join-Path ([System.IO.Path]::GetTempPath()) "po-gcp-sa-$([guid]::NewGuid().ToString('N')).json"
try {
    Write-Host "3/4 Creating temporary JSON key and uploading to Key Vault $VaultName..."
    gcloud iam service-accounts keys create $tmpKey --iam-account $saEmail --project $ProjectId
    az keyvault secret set --vault-name $VaultName --name "PoPunkouterSoftware--Gcp--ServiceAccountJson" --file $tmpKey --output none
    az keyvault secret set --vault-name $VaultName --name "PoPunkouterSoftware--Gcp--ProjectId" --value $ProjectId --output none
}
finally {
    if (Test-Path $tmpKey) {
        Remove-Item -LiteralPath $tmpKey -Force
    }
}

Write-Host "4/4 Done! Restart app-popunkoutersoftware2 (or wait for Key Vault reload) and click 'Train in cloud' on /global/queue."

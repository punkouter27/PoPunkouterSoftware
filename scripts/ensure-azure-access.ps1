# Makes Azure and GitHub match what PoPunkouterSoftware needs: the app identity's roles, the CI deploy identity, and the
# repo variables the deploy workflow reads. Run by a subscription owner:  pwsh scripts/ensure-azure-access.ps1
# Since 2026-11-23 the app, its plan and its storage live in PoShared (moved from the deleted
# PoPunkouterSoftware group). So CI gets Website Contributor on the ONE site, not Contributor on a
# group that also holds the shared vault and AI account, and no budget is written here: PoShared's
# own po-monthly budget ($25) covers this app and must not be reset by this script.
$Repo = 'PoPunkouterSoftware'; $Branch = 'master'; $ResourceGroup = 'PoShared'; $App = 'app-popunkoutersoftware2'
$Identity = 'system'          # 'system', or the name of a user-assigned identity in PoShared
$KeyVaultAccess = $true
$DeployResourceGroups = @()
$DeployRoles = @('Website Contributor|/resourceGroups/PoShared/providers/Microsoft.Web/sites/app-popunkoutersoftware2'
    # deploy.yml rolls the UNITE tools service to each new image (az containerapp update): that ONE app, nothing else
    'Contributor|/resourceGroups/PoShared/providers/Microsoft.App/containerApps/ca-unite-tools')
$MonthlyBudgetUsd = 0            # 0 = skip the budget step (see above)
$AppRoles = @(                  # role | scope under the subscription ('' = the subscription itself)
    'Storage Table Data Contributor|/resourceGroups/PoShared/providers/Microsoft.Storage/storageAccounts/stpopunkoutersoftware2'
    'Storage Blob Data Contributor|/resourceGroups/PoShared/providers/Microsoft.Storage/storageAccounts/stpopunkoutersoftware2'
    # read-only, the UNITE brain & cloud model store: the owner-only live player streams brains/models from it (UNITE R44)
    'Storage Blob Data Reader|/resourceGroups/PoShared/providers/Microsoft.Storage/storageAccounts/stpobrains'
    # user-delegation SAS signing on stpobrains: lets the Azure site hand GCP Spot VMs short-lived read-only links to cloud-created models
    'Storage Blob Delegator|/resourceGroups/PoShared/providers/Microsoft.Storage/storageAccounts/stpobrains'
    'Key Vault Secrets User|/resourceGroups/PoShared/providers/Microsoft.KeyVault/vaults/kv-poshared2'
    'Reader|'
    'Monitoring Reader|'
    'Cost Management Reader|'
)
# ---- Same in every Po web repo below this line. Idempotent: re-run it after any re-provision. ----
# Grants exactly what the app and its CI need, so "the old resources had a role nobody wrote down"
# cannot happen again. Needs Owner (or User Access Administrator) on the subscription.
$ErrorActionPreference = 'Stop'
$Sub = '14d963a2-badc-4a1f-9900-553bf01f8de2'; $Tenant = '28e2074a-9756-49cb-9bde-314aba4d2bbe'; $Vault = 'kv-poshared2'
function Step($what) { if ($LASTEXITCODE) { throw "$what failed ($LASTEXITCODE)" } "  ok  $what" }
az account set -s $Sub

# 1. The app's identity: data roles, plus get/list on the shared vault (an access-policy vault, not RBAC).
$mi = if ($Identity -eq 'system') { az webapp identity show -g $ResourceGroup -n $App --query principalId -o tsv }
      else { az identity show -g PoShared -n $Identity --query principalId -o tsv }
if (!$mi) { throw "$App has no '$Identity' identity" }
foreach ($g in $AppRoles) {
    $role, $scope = $g -split '\|', 2
    az role assignment create --assignee-object-id $mi --assignee-principal-type ServicePrincipal --role $role --scope "/subscriptions/$Sub$scope" -o none; Step "app: $role @ $(if ($scope) { $scope } else { 'subscription' })"
}
if ($KeyVaultAccess) { az keyvault set-policy -n $Vault --object-id $mi --secret-permissions get list -o none; Step "app: $Vault get/list" }

# 2. The CI deploy identity: GitHub OIDC, no secret, Contributor on its own resource group(s) only.
$name = "gh-$($Repo.ToLower())-deploy"
$appId = az ad app list --display-name $name --query "[0].appId" -o tsv
if (!$appId) { $appId = az ad app create --display-name $name --query appId -o tsv }
$spId = az ad sp list --filter "appId eq '$appId'" --query "[0].id" -o tsv
if (!$spId) { $spId = az ad sp create --id $appId --query id -o tsv }
$repoId = gh api "repos/punkouter27/$Repo" -q .id
$have = @(az ad app federated-credential list --id $appId --query "[].subject" -o tsv)
$i = $have.Count
foreach ($s in "repo:punkouter27/${Repo}:ref:refs/heads/$Branch", "repo:punkouter27/${Repo}:environment:production",
               "repo:punkouter27@121304072/${Repo}@${repoId}:ref:refs/heads/$Branch", "repo:punkouter27@121304072/${Repo}@${repoId}:environment:production") {
    if ($s -in $have) { continue }
    $i++; $f = Join-Path $env:TEMP "fc-$Repo-$i.json"
    @{ name = "gh27-$i"; issuer = 'https://token.actions.githubusercontent.com'; subject = $s; audiences = @('api://AzureADTokenExchange') } | ConvertTo-Json -Compress | Set-Content $f
    az ad app federated-credential create --id $appId --parameters "@$f" -o none; $code = $LASTEXITCODE; Remove-Item $f; $LASTEXITCODE = $code; Step "deploy: trust $s"
}
foreach ($rg in $DeployResourceGroups) {
    az role assignment create --assignee-object-id $spId --assignee-principal-type ServicePrincipal --role Contributor --scope "/subscriptions/$Sub/resourceGroups/$rg" -o none; Step "deploy: Contributor @ $rg"
}

foreach ($g in $DeployRoles) {   # only repos whose CI applies subscription-scope Bicep set these
    $role, $scope = $g -split '\|', 2
    az role assignment create --assignee-object-id $spId --assignee-principal-type ServicePrincipal --role $role --scope "/subscriptions/$Sub$scope" -o none; Step "deploy: $role @ $(if ($scope) { $scope } else { 'subscription' })"
}

# 3. What the workflow reads. Variables, not secrets: none of these is a secret.
foreach ($v in @{ AZURE_CLIENT_ID = $appId; AZURE_TENANT_ID = $Tenant; AZURE_SUBSCRIPTION_ID = $Sub; AZURE_WEBAPP_NAME = $App; AZURE_RESOURCE_GROUP = $ResourceGroup }.GetEnumerator()) {
    gh variable set $v.Key -R "punkouter27/$Repo" --body $v.Value; Step "github var $($v.Key)"
}

# 4. A monthly budget on the resource group that emails at 50% and 100% spent and at a 100% forecast.
if ($MonthlyBudgetUsd -le 0) { "  skip budget (none owned by this repo)"; return }
$notify = @{}
foreach ($t in @('Actual', 50), @('Actual', 100), @('Forecasted', 100)) {
    $notify["$($t[0])$($t[1])"] = @{ enabled = $true; operator = 'GreaterThan'; threshold = $t[1]; thresholdType = $t[0]; contactEmails = @('punkouter27@gmail.com') }
}
$f = Join-Path $env:TEMP "budget-$Repo.json"
@{ properties = @{ category = 'Cost'; amount = $MonthlyBudgetUsd; timeGrain = 'Monthly'; notifications = $notify
    timePeriod = @{ startDate = '2026-10-01T00:00:00Z'; endDate = '2031-12-31T00:00:00Z' } } } | ConvertTo-Json -Depth 6 -Compress | Set-Content $f
az rest --method put --body "@$f" -o none --url "https://management.azure.com/subscriptions/$Sub/resourceGroups/$ResourceGroup/providers/Microsoft.Consumption/budgets/po-monthly?api-version=2023-05-01"
$code = $LASTEXITCODE; Remove-Item $f; $LASTEXITCODE = $code; Step "budget: `$$MonthlyBudgetUsd/month on $ResourceGroup"

using './main.bicep'

// Values match the live resources in resource group 'PoShared' (West US 2; moved there
// from the deleted 'PoPunkouterSoftware' group on 2026-11-23).
param appName = 'app-popunkoutersoftware2'
// Resources live in West US 2, but PoShared's default location is East US 2 —
// pin it so the site is created alongside the existing plan/storage.
param location = 'westus2'
param appServicePlanName = 'asp-PoPunkouterSoftware-f1'
param storageAccountName = 'stpopunkoutersoftware2'
param appServicePlanSku = 'F1'

// The UNITE tools service key, read from the environment so it never sits in this file. Before a deployment:
//   $env:UNITE_TOOLS_KEY = az keyvault secret show --vault-name kv-poshared2 -n PoPunkouterSoftware--UniteTools--ApiKey --query value -o tsv
param uniteToolsKey = readEnvironmentVariable('UNITE_TOOLS_KEY')

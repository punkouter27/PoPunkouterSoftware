// The UNITE tools service (owner, 2026-12-09): the Python half of Step 1 when the site runs in Azure. A Container App
// on the Consumption plan that scales to zero (about $0 a month inside the free grant), running the repo's UNITE tools
// (scripts/unite-tools-service). It builds models made from code and keeps them in the blob store
// stpobrains/creatures, which the site reads (its Storage Blob Data Reader on stpobrains covers the container).
//
// The image is built and pushed to GHCR by .github/workflows/deploy.yml, which also rolls the app to the new tag;
// this template creates the app on the :latest tag. The package must be public on GHCR (no registry secret).
// The service key is the Key Vault secret PoPunkouterSoftware--UniteTools--ApiKey, passed in at deploy time.
//
// Deploy on its own (what-if on 2026-12-09: main.bicep also re-creates two existing role assignments on the site's
// storage under other names, which fails), creating only the environment, the app, the container and its role:
//   az deployment group create -g PoShared -f infra/modules/unite-tools.bicep -p location=westus2 \
//     image=ghcr.io/punkouter27/popunkoutersoftware-unite-tools:latest \
//     toolsKey=$(az keyvault secret show --vault-name kv-poshared2 -n PoPunkouterSoftware--UniteTools--ApiKey --query value -o tsv)
targetScope = 'resourceGroup'

@description('Region for the Container Apps environment and app (the site is in West US 2).')
param location string

@description('Container Apps environment (Consumption only, no Log Analytics: logs stream with az containerapp logs show).')
param environmentName string = 'cae-poshared'

@description('Container App name.')
param appName string = 'ca-unite-tools'

@description('Container image of the tools service.')
param image string

@description('Storage account of the UNITE brain store; the models made on the site go in its creatures container.')
param brainsStorageAccountName string = 'stpobrains'

@description('Storage account of the PoPunkouterSoftware site (UniteBehaviours table and unite-runs/_factory/* blobs).')
param appStorageAccountName string = 'stpopunkoutersoftware2'

@description('Shared key the site sends as X-Unite-Key (Key Vault PoPunkouterSoftware--UniteTools--ApiKey).')
@secure()
param toolsKey string

@description('Optional principalId of the web app managed identity; when set, grants Storage Blob Delegator on stpobrains so the site can sign short-lived read-only SAS links for GCP training VMs.')
param sitePrincipalId string = ''

@description('Name of the scheduled Container Apps Job that runs the cloud-only UNITE Software Factory loop.')
param factoryJobName string = 'caj-unite-factory'

@description('Cron expression (UTC) for the scheduled UNITE Software Factory loop (default: every 15 minutes).')
param factoryCron string = '*/15 * * * *'

@description('Optional GCP project ID for Google Cloud Spot GPU/CPU training (Key Vault PoPunkouterSoftware--Gcp--ProjectId).')
param gcpProjectId string = ''

@description('Optional GCP service account JSON for unattended Google Cloud Spot GPU/CPU training (Key Vault PoPunkouterSoftware--Gcp--ServiceAccountJson).')
@secure()
param gcpServiceAccountJson string = ''

@description('Optional Google Colab ADC JSON for unattended Colab GPU training (Key Vault PoPunkouterSoftware--Colab--AdcJson).')
@secure()
param colabAdcJson string = ''

resource managedEnv 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: environmentName
  location: location
  properties: {
    zoneRedundant: false
  }
}

resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    managedEnvironmentId: managedEnv.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      secrets: [
        {
          name: 'unite-tools-key'
          value: toolsKey
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'unite-tools'
          image: image
          resources: {
            cpu: json('2.0')
            memory: '4Gi'
          }
          env: [
            { name: 'UNITE_TOOLS_KEY', secretRef: 'unite-tools-key' }
            { name: 'UNITE_BLOB_URL', value: 'https://${brainsStorageAccountName}.blob.${environment().suffixes.storage}' }
            { name: 'UNITE_BLOB_CONTAINER', value: 'creatures' }
          ]
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/health', port: 8080 }
              periodSeconds: 3
              failureThreshold: 40
            }
          ]
        }
      ]
      // One replica at most: builds are serialised in the service and jobs live in its memory. The site polls a
      // build every 2 s, which keeps the replica up until it ends; it scales to zero after the quiet cooldown.
      scale: {
        minReplicas: 0
        maxReplicas: 1
        rules: [
          {
            name: 'http'
            http: { metadata: { concurrentRequests: '20' } }
          }
        ]
      }
    }
  }
}

resource brains 'Microsoft.Storage/storageAccounts@2024-01-01' existing = {
  name: brainsStorageAccountName
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2024-01-01' existing = {
  parent: brains
  name: 'default'
}

resource creatures 'Microsoft.Storage/storageAccounts/blobServices/containers@2024-01-01' = {
  parent: blobService
  name: 'creatures'
  properties: {
    publicAccess: 'None'
  }
}

// Write access to the creatures container (models made on the site) and, since phase 3 (2026-12-10), the brains
// container: Mark Complete in Azure publishes brains there with brains.py and keeps their index in brains/_index/.
var storageBlobDataContributorRoleId = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'

resource creaturesWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(creatures.id, app.id, storageBlobDataContributorRoleId)
  scope: creatures
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageBlobDataContributorRoleId)
    principalId: app.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource brainStore 'Microsoft.Storage/storageAccounts/blobServices/containers@2024-01-01' existing = {
  parent: blobService
  name: 'brains'
}

resource brainsWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(brainStore.id, app.id, storageBlobDataContributorRoleId)
  scope: brainStore
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageBlobDataContributorRoleId)
    principalId: app.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// Storage Blob Delegator on stpobrains for the web app so UniteCloudCreatures.FileLinksAsync can call
// GetUserDelegationKeyAsync when handing cloud-created model packages to GCP Spot training VMs.
var storageBlobDelegatorRoleId = 'db58b8e5-c6ad-4a2a-8342-4190687cbf4a'
var storageTableDataContributorRoleId = '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3'

resource siteBrainsDelegator 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(sitePrincipalId)) {
  name: guid(brains.id, sitePrincipalId, storageBlobDelegatorRoleId)
  scope: brains
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageBlobDelegatorRoleId)
    principalId: sitePrincipalId
    principalType: 'ServicePrincipal'
  }
}

// ─── Scheduled UNITE Software Factory Job (cloud-only: Colab GPU + GCP Spot GPU/CPU) ─────────
// Decouples the 15-minute factory autopilot loop from App Service F1 and removes all PC/laptop dependencies.
var factorySecrets = concat(
  empty(gcpServiceAccountJson) ? [] : [
    { name: 'gcp-sa-json', value: gcpServiceAccountJson }
  ],
  empty(colabAdcJson) ? [] : [
    { name: 'colab-adc-json', value: colabAdcJson }
  ]
)

var factoryEnv = concat(
  [
    { name: 'UNITE_CLOUD_ONLY', value: '1' }
    { name: 'UNITE_FACTORY_HOST', value: 'azure-${factoryJobName}' }
    { name: 'UNITE_AZURE_STORAGE_ACCOUNT', value: appStorageAccountName }
    { name: 'UNITE_BLOB_URL', value: 'https://${brainsStorageAccountName}.blob.${environment().suffixes.storage}' }
    { name: 'UNITE_BLOB_CONTAINER', value: 'creatures' }
  ],
  empty(gcpProjectId) ? [] : [
    { name: 'GCP_PROJECT_ID', value: gcpProjectId }
  ],
  empty(gcpServiceAccountJson) ? [] : [
    { name: 'GCP_SERVICE_ACCOUNT_JSON', secretRef: 'gcp-sa-json' }
  ],
  empty(colabAdcJson) ? [] : [
    { name: 'COLAB_ADC_JSON', secretRef: 'colab-adc-json' }
  ]
)

resource factoryJob 'Microsoft.App/jobs@2024-03-01' = {
  name: factoryJobName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    environmentId: managedEnv.id
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: 1800
      replicaRetryLimit: 0
      scheduleTriggerConfig: {
        cronExpression: factoryCron
        parallelism: 1
        replicaCompletionCount: 1
      }
      secrets: factorySecrets
    }
    template: {
      containers: [
        {
          name: 'unite-factory'
          image: image
          command: ['python', 'scripts/unite-tools-service/run_factory_job.py']
          resources: {
            cpu: json('1.0')
            memory: '2Gi'
          }
          env: factoryEnv
        }
      ]
    }
  }
}

resource appStorage 'Microsoft.Storage/storageAccounts@2024-01-01' existing = {
  name: appStorageAccountName
}

resource factoryCreaturesWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(creatures.id, factoryJob.id, storageBlobDataContributorRoleId)
  scope: creatures
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageBlobDataContributorRoleId)
    principalId: factoryJob.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource factoryBrainsWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(brainStore.id, factoryJob.id, storageBlobDataContributorRoleId)
  scope: brainStore
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageBlobDataContributorRoleId)
    principalId: factoryJob.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource factoryAppBlobWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(appStorage.id, factoryJob.id, storageBlobDataContributorRoleId)
  scope: appStorage
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageBlobDataContributorRoleId)
    principalId: factoryJob.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource factoryAppTableWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(appStorage.id, factoryJob.id, storageTableDataContributorRoleId)
  scope: appStorage
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageTableDataContributorRoleId)
    principalId: factoryJob.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

output fqdn string = app.properties.configuration.ingress.fqdn
output principalId string = app.identity.principalId
output factoryJobName string = factoryJob.name
output factoryJobPrincipalId string = factoryJob.identity.principalId

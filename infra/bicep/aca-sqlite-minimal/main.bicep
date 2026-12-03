/*
================================================================================
Scenario 4: Minimal / Low-Cost Azure Container Apps + SQLite (Azure Files)
================================================================================
What this template deploys:
  1. Log Analytics Workspace + Azure Container Apps Managed Environment.
  2. Azure Storage Account + Azure File Share (`mapdoc-data`) mounted at `/data`
     so SQLite persists across container restarts and image updates.
  3. Single-replica Container App (`minReplicas: 1`, `maxReplicas: 1`) running
     `ghcr.io/johnstrand/json-map-documenter:latest` with:
     - `Database__Provider=Sqlite`
     - `ConnectionStrings__Sqlite=Data Source=/data/mapdoc.db`
     - `Auth__Provider=None` (open access; optionally override with Entra/OIDC!)

Important notes:
  - SQLite is single-writer, so `maxReplicas` is intentionally locked to `1`.
  - Best suited for personal sandboxes, PoCs, demos, or small internal teams.
  - Because `Auth__Provider=None` by default here, do NOT expose sensitive
    production schemas publicly without enabling `Auth__Provider=EntraId` or `Oidc`
    (or restricting ingress).

Deploy command:
  az group create --name rg-mapdoc-minimal --location westeurope
  az deployment group create \
    --resource-group rg-mapdoc-minimal \
    --template-file infra/bicep/aca-sqlite-minimal/main.bicep \
    --parameters infra/bicep/aca-sqlite-minimal/main.bicepparam
================================================================================
*/

targetScope = 'resourceGroup'

@description('Azure region for all resources (e.g., "westeurope", "eastus", "swedencentral").')
param location string = resourceGroup().location

@description('Base name for the Container Apps environment and Container App.')
param appName string = 'mapdoc-demo'

@description('Container image to deploy from GHCR (or ACR).')
param containerImage string = 'ghcr.io/johnstrand/json-map-documenter:latest'

@description('Globally unique Storage Account name (3-24 lowercase alphanumeric characters only, no hyphens).')
param storageAccountName string = 'mapdoc${uniqueString(resourceGroup().id)}'

@description('Azure File Share name mounted to /data inside the MapDoc container.')
param fileShareName string = 'mapdoc-data'

@description('Set true to populate the OrderToCash showcase demo types and mapping on first startup.')
param seedDemoData bool = true

var logAnalyticsName = '${appName}-logs-${uniqueString(resourceGroup().id)}'
var environmentName = '${appName}-env'
var storageMountName = 'mapdoc-sqlite-storage'

resource storageAccount 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageAccountName
  location: location
  sku: {
    name: 'Standard_LRS'
  }
  kind: 'StorageV2'
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
  }
}

resource fileServices 'Microsoft.Storage/storageAccounts/fileServices@2023-05-01' = {
  parent: storageAccount
  name: 'default'
}

resource fileShare 'Microsoft.Storage/storageAccounts/fileServices/shares@2023-05-01' = {
  parent: fileServices
  name: fileShareName
  properties: {
    shareQuota: 5
  }
}

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: logAnalyticsName
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
  }
}

resource containerAppEnv 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: environmentName
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalytics.properties.customerId
        sharedKey: logAnalytics.listKeys().primarySharedKey
      }
    }
  }
}

resource envStorage 'Microsoft.App/managedEnvironments/storages@2024-03-01' = {
  parent: containerAppEnv
  name: storageMountName
  properties: {
    azureFile: {
      accountName: storageAccount.name
      accountKey: storageAccount.listKeys().keys[0].value
      shareName: fileShare.name
      accessMode: 'ReadWrite'
    }
  }
}

resource containerApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  properties: {
    managedEnvironmentId: containerAppEnv.id
    configuration: {
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
    }
    template: {
      containers: [
        {
          name: 'mapdoc'
          image: containerImage
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: [
            {
              name: 'Database__Provider'
              value: 'Sqlite'
            }
            {
              name: 'ConnectionStrings__Sqlite'
              value: 'Data Source=/data/mapdoc.db'
            }
            {
              name: 'Database__AutoMigrate'
              value: 'true'
            }
            {
              name: 'Database__SeedDemoData'
              value: string(seedDemoData)
            }
            {
              name: 'Auth__Provider'
              value: 'None'
            }
          ]
          volumeMounts: [
            {
              volumeName: 'sqlite-data'
              mountPath: '/data'
            }
          ]
          probes: [
            {
              type: 'Liveness'
              httpGet: {
                path: '/health'
                port: 8080
              }
              initialDelaySeconds: 10
              periodSeconds: 30
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/health'
                port: 8080
              }
              initialDelaySeconds: 5
              periodSeconds: 10
            }
          ]
        }
      ]
      volumes: [
        {
          name: 'sqlite-data'
          storageName: storageMountName
          storageType: 'AzureFile'
        }
      ]
      scale: {
        // SQLite requires a single writer replica
        minReplicas: 1
        maxReplicas: 1
      }
    }
  }
  dependsOn: [
    envStorage
  ]
}

@description('Public HTTPS URL of your MapDoc Container App.')
output appUrl string = 'https://${containerApp.properties.configuration.ingress.fqdn}'

@description('Health probe URL exposed by MapDoc.')
output healthCheckUrl string = 'https://${containerApp.properties.configuration.ingress.fqdn}/health'

@description('Name of the Azure Storage Account holding the SQLite database file share.')
output storageAccountName string = storageAccount.name

/*
================================================================================
Scenario 2: Azure Container Apps + Azure Database for PostgreSQL + Entra ID
================================================================================
What this template deploys:
  1. Log Analytics Workspace + Azure Container Apps Managed Environment.
  2. Azure Database for PostgreSQL Flexible Server (PostgreSQL 16, Standard_B1ms)
     with a `mapdoc` database and Azure services firewall rule.
  3. Azure Container App running `ghcr.io/johnstrand/json-map-documenter:latest`
     with in-app OpenID Connect authentication (`Auth__Provider=EntraId`) and
     EF Core PostgreSQL provider (`Database__Provider=PostgreSql`).

Prerequisites before deploying:
  1. Register an App Registration in Microsoft Entra ID:
       Azure Portal -> Microsoft Entra ID -> App registrations -> + New registration
       - Name: "MapDoc (Container Apps)"
       - Supported account types: Single-tenant (or multi-tenant if desired)
       - Redirect URI (Web): add the `entraRedirectUri` output after deployment
         (`https://<aca-fqdn>/signin-oidc`)
  2. Copy:
       - Directory (tenant) ID -> `entraTenantId`
       - Application (client) ID -> `entraClientId`
  3. Under Certificates & secrets -> + New client secret -> copy the **Value**
     (NOT the Secret ID!) -> `entraClientSecret`.

Deploy command:
  az group create --name rg-mapdoc-aca-pg --location westeurope
  az deployment group create \
    --resource-group rg-mapdoc-aca-pg \
    --template-file infra/bicep/aca-postgres-entra/main.bicep \
    --parameters infra/bicep/aca-postgres-entra/main.bicepparam \
    --parameters postgresAdminPassword='<STRONG_PG_PASSWORD>' entraClientSecret='<ENTRA_CLIENT_SECRET_VALUE>'

Post-deployment steps:
  1. Add `entraRedirectUri` (`https://<fqdn>/signin-oidc`) under Entra ID ->
     App registrations -> <Your App> -> Authentication -> Web -> Redirect URIs.
  2. Optionally add `entraPostLogoutRedirectUri` (`https://<fqdn>/signout-callback-oidc`)
     under Front-channel logout URL / Web redirect URIs.
  3. Open `appUrl` in your browser!
================================================================================
*/

targetScope = 'resourceGroup'

@description('Azure region for all resources (e.g., "westeurope", "eastus", "swedencentral").')
param location string = resourceGroup().location

@description('Base prefix used to name the Log Analytics workspace, Container Apps environment, and Container App.')
param appName string = 'mapdoc'

@description('Container image to deploy from GHCR (or ACR).')
param containerImage string = 'ghcr.io/johnstrand/json-map-documenter:latest'

@description('Globally unique PostgreSQL Flexible Server name (becomes <postgresServerName>.postgres.database.azure.com). Lowercase letters, numbers, and hyphens only.')
param postgresServerName string = '${appName}-pg-${uniqueString(resourceGroup().id)}'

@description('PostgreSQL Flexible Server database name created for MapDoc.')
param postgresDatabaseName string = 'mapdoc'

@description('PostgreSQL administrator username.')
param postgresAdminLogin string = 'mapdocadmin'

@secure()
@description('PostgreSQL administrator password. Pass via CLI --parameters postgresAdminPassword=... instead of committing to Git.')
param postgresAdminPassword string

@description('PostgreSQL Flexible Server SKU. "Standard_B1ms" is cost-effective for small/medium teams.')
param postgresSkuName string = 'Standard_B1ms'

@description('''
Microsoft Entra ID authority base URL.
Defaults to the current Azure cloud's authentication endpoint (`environment().authentication.loginEndpoint`, e.g., `https://login.microsoftonline.com/` in Azure Public Cloud).
MapDoc combines this with entraTenantId to form `<Instance>/<TenantId>/v2.0`.
''')
param entraInstance string = environment().authentication.loginEndpoint

@description('''
Microsoft Entra ID Directory (tenant) ID GUID (or "common"/"organizations" for multi-tenant).
Where to find it: Azure Portal -> Microsoft Entra ID -> Overview -> "Tenant ID".
Format: GUID, e.g., "11111111-2222-3333-4444-555555555555".
''')
param entraTenantId string

@description('''
Application (client) ID GUID of your Entra ID App Registration.
Where to find it: Entra ID -> App registrations -> <Your App> -> Overview -> "Application (client) ID".
Format: GUID, e.g., "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee".
''')
param entraClientId string

@secure()
@description('''
Client secret VALUE (not Secret ID!) from Entra ID -> App registrations -> <Your App> -> Certificates & secrets.
Optional only if your Entra App Registration is configured as a public client with PKCE; recommended for confidential Web apps.
Pass via CLI --parameters entraClientSecret=...
''')
param entraClientSecret string = ''

@description('''
Controls MapDoc user authorization after Entra ID signs the user in:
- false (recommended): Allowlist mode — only users in the Users table (or InitialAdminEmail) can enter.
- true: Any authenticated user in your Entra tenant is auto-provisioned as a standard User.
''')
param allowAnyAuthenticatedUser bool = false

@description('''
Allows authenticated users who are not yet in the Users table to submit a self-service access request (requires allowAnyAuthenticatedUser = false):
- false (default): Unknown authenticated users see "Access Not Authorized" and must be pre-added by an Admin.
- true: Unknown authenticated users can submit an access request; Admins review pending/denied requests in /users -> Grants & Denied Grants.
''')
param allowAuthenticatedUserAccessRequest bool = false

@description('''
Optional comma-separated email(s) seeded as enabled Admin users at startup (e.g., "alice@contoso.com").
Leave empty to let the first authenticated user claim Admin on the one-time /setup screen.
''')
param initialAdminEmail string = ''

@description('Set true only to seed the sample OrderToCash demo data on an empty database.')
param seedDemoData bool = false

var logAnalyticsName = '${appName}-logs-${uniqueString(resourceGroup().id)}'
var environmentName = '${appName}-env'
var postgresConnectionString = 'Host=${postgresServer.properties.fullyQualifiedDomainName};Port=5432;Database=${postgresDatabaseName};Username=${postgresAdminLogin};Password=${postgresAdminPassword};SSL Mode=Require;Trust Server Certificate=false;'
var hasEntraSecret = !empty(entraClientSecret)

var containerSecrets = concat(
  [
    {
      name: 'db-connection-string'
      value: postgresConnectionString
    }
  ],
  hasEntraSecret
    ? [
        {
          name: 'entra-client-secret'
          value: entraClientSecret
        }
      ]
    : []
)

var containerEnv = concat(
  [
    {
      name: 'Database__Provider'
      value: 'PostgreSql'
    }
    {
      name: 'ConnectionStrings__DefaultConnection'
      secretRef: 'db-connection-string'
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
      value: 'EntraId'
    }
    {
      name: 'Auth__AllowAnyAuthenticatedUser'
      value: string(allowAnyAuthenticatedUser)
    }
    {
      name: 'Auth__AllowAuthenticatedUserAccessRequest'
      value: string(allowAuthenticatedUserAccessRequest)
    }
    {
      name: 'Auth__InitialAdminEmail'
      value: initialAdminEmail
    }
    {
      name: 'Auth__EntraId__Instance'
      value: entraInstance
    }
    {
      name: 'Auth__EntraId__TenantId'
      value: entraTenantId
    }
    {
      name: 'Auth__EntraId__ClientId'
      value: entraClientId
    }
  ],
  hasEntraSecret
    ? [
        {
          name: 'Auth__EntraId__ClientSecret'
          secretRef: 'entra-client-secret'
        }
      ]
    : []
)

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

resource postgresServer 'Microsoft.DBforPostgreSQL/flexibleServers@2023-12-01-preview' = {
  name: postgresServerName
  location: location
  sku: {
    name: postgresSkuName
    tier: 'Burstable'
  }
  properties: {
    version: '16'
    administratorLogin: postgresAdminLogin
    administratorLoginPassword: postgresAdminPassword
    storage: {
      storageSizeGB: 32
    }
    backup: {
      backupRetentionDays: 7
      geoRedundantBackup: 'Disabled'
    }
    highAvailability: {
      mode: 'Disabled'
    }
  }
}

// Allow Azure services (including Container Apps outbound IPs) to connect
resource postgresAllowAzure 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2023-12-01-preview' = {
  parent: postgresServer
  name: 'AllowAllAzureServices'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

resource postgresDb 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2023-12-01-preview' = {
  parent: postgresServer
  name: postgresDatabaseName
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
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
      secrets: containerSecrets
    }
    template: {
      containers: [
        {
          name: 'mapdoc'
          image: containerImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: containerEnv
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
      scale: {
        minReplicas: 1
        maxReplicas: 2
      }
    }
  }
  dependsOn: [
    postgresDb
    postgresAllowAzure
  ]
}

@description('Public HTTPS URL of your MapDoc Container App.')
output appUrl string = 'https://${containerApp.properties.configuration.ingress.fqdn}'

@description('Health probe URL exposed by MapDoc.')
output healthCheckUrl string = 'https://${containerApp.properties.configuration.ingress.fqdn}/health'

@description('Add THIS exact URL as a Web Redirect URI in Entra ID -> App registrations -> <Your App> -> Authentication -> Web -> Redirect URIs.')
output entraRedirectUri string = 'https://${containerApp.properties.configuration.ingress.fqdn}/signin-oidc'

@description('Sign-out callback URL (add as Front-channel logout URL or Web Redirect URI if configuring full OIDC sign-out in Entra ID).')
output entraPostLogoutRedirectUri string = 'https://${containerApp.properties.configuration.ingress.fqdn}/signout-callback-oidc'

@description('Fully qualified domain name of the provisioned PostgreSQL Flexible Server.')
output postgresServerFqdn string = postgresServer.properties.fullyQualifiedDomainName
